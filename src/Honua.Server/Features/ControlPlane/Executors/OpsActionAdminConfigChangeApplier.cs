// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane.Executors;

// Each action is validated before any side effect, so a malformed or unknown payload fails closed and never partially applies.
internal sealed partial class OpsActionAdminConfigChangeApplier(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<OpsActionAdminConfigChangeApplier> logger) : IAdminConfigChangeApplier
{
    private const string ActorName = "system:ops-action";

    public async Task<string?> ApplyAsync(string? changePayload, CancellationToken cancellationToken = default)
    {
        // Parse + registry check first: fail closed before opening a scope or touching state.
        var request = OpsActionRequest.Parse(changePayload);
        if (!OpsActionCatalog.IsRegistered(request.Name))
        {
            throw new OpsActionException($"Unknown ops action '{request.Name}'.");
        }

        if (OpsActionCatalog.Actions[request.Name].Tier == OpsRemediationTier.Never)
        {
            throw new OpsActionException($"The ops action '{request.Name}' is blocked.");
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = timeProvider.GetUtcNow();

        var outcome = request.Name switch
        {
            OpsActionNames.RedriveDeadLetters => await RedriveDeadLettersAsync(services, request, now, cancellationToken).ConfigureAwait(false),
            OpsActionNames.RequeueStuckJob => await RequeueStuckJobAsync(new(services, request, now), cancellationToken).ConfigureAwait(false),
            OpsActionNames.PauseChannel => await SetChannelPausedAsync(services, request, paused: true, now, cancellationToken).ConfigureAwait(false),
            OpsActionNames.ResumeChannel => await SetChannelPausedAsync(services, request, paused: false, now, cancellationToken).ConfigureAwait(false),
            OpsActionNames.TuneBoundedAdmission => TuneBoundedAdmission(services, request),
            OpsActionNames.ComposeApplyConfig => throw new OpsActionException(ComposeExecutorCodes.ConfigUnsupported),
            OpsActionNames.ComposeRestartService => await RestartComposeServiceAsync(services, request, cancellationToken).ConfigureAwait(false),
            OpsActionNames.RestartEcs => await RestartRegisteredEcsAsync(services, request, cancellationToken).ConfigureAwait(false),
            OpsActionNames.RestartLambda => await RestartRegisteredLambdaAsync(services, request, cancellationToken).ConfigureAwait(false),
            OpsActionNames.SetConfig => await SetRegisteredConfigAsync(services, request, cancellationToken).ConfigureAwait(false),
            _ => throw new OpsActionException($"Unknown ops action '{request.Name}'."),
        };

        var changeId = $"opsaction-{Guid.NewGuid():N}";
        await WriteTimelineEventAsync(services, request.Name, outcome, changeId, now, cancellationToken).ConfigureAwait(false);
        Log.OpsActionApplied(logger, request.Name, changeId);
        return changeId;
    }

    private static async Task<OpsActionOutcome> RedriveDeadLettersAsync(
        IServiceProvider services,
        OpsActionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var store = ResolveDispatchStore(services);
        var limit = AlertRedriveBatchLimit.Resolve(request.MaxCount);
        var count = await store.RedriveDeadLettersAsync(now, limit, cancellationToken).ConfigureAwait(false);
        return new OpsActionOutcome(
            "alert-dispatch",
            "dead-letters",
            $"Redrove {count.ToString(CultureInfo.InvariantCulture)} dead-lettered alert dispatch row(s).");
    }

    private readonly record struct RequeueJobContext(IServiceProvider Services, OpsActionRequest Request, DateTimeOffset Now);

    private static async Task<OpsActionOutcome> RequeueStuckJobAsync(
        RequeueJobContext context,
        CancellationToken cancellationToken)
    {
        var operationId = ResolveValidatedJobOperationId(context.Request);
        var jobStore = context.Services.GetService<IExecutionJobStore>()
            ?? throw new OpsActionException("The execution job store is unavailable for the active data provider.");
        var jobQueue = context.Services.GetService<IJobQueue>()
            ?? throw new OpsActionException("The execution job queue is unavailable for the active data provider.");

        var currentOptions = context.Services.GetService<IOptionsMonitor<OpsFindingsOptions>>()?.CurrentValue ?? new OpsFindingsOptions();
        var policy = new StuckJobRequeuePolicy(
            TimeSpan.FromMinutes(Math.Max(1, currentOptions.StuckJobGraceMinutes)),
            Math.Max(1, currentOptions.StuckJobMaxRequeueAttempts));

        var current = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        var decision = StuckJobRequeueGuard.Evaluate(current, context.Now, policy);
        if (!decision.IsEligible)
        {
            throw new OpsActionException($"The execution job '{operationId}' cannot be requeued ({decision.Reason}).");
        }

        return await CommitAndEnqueueRequeueAsync(context, (jobStore, jobQueue, current!, decision), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<OpsActionOutcome> CommitAndEnqueueRequeueAsync(
        RequeueJobContext context,
        (IExecutionJobStore Store, IJobQueue Queue, ExecutionJobRecord Current, StuckJobRequeueDecision Decision) plan,
        CancellationToken cancellationToken)
    {
        var operationId = plan.Current.OperationId;
        var requeued = StuckJobRequeueGuard.BuildRequeuedRecord(plan.Current, context.Now, plan.Decision);
        if (!await plan.Store.TrySetAsync(requeued, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            throw new OpsActionException($"The execution job '{operationId}' changed concurrently and was not requeued.");
        }

        context.Services.GetService<ExecutionJobCancellationTokens>()?.Revoke(operationId, plan.Current.ClaimedBy!);
        await plan.Queue.RequeueAsync(
            requeued.OperationId,
            requeued.Priority,
            plan.Decision.RetryDelay > TimeSpan.Zero ? plan.Decision.RetryDelay : null,
            cancellationToken).ConfigureAwait(false);

        return new OpsActionOutcome(
            "execution-job",
            operationId,
            $"Requeued stuck execution job '{operationId}' for attempt {(plan.Current.AttemptCount + 1).ToString(CultureInfo.InvariantCulture)}/{plan.Decision.MaxAttempts.ToString(CultureInfo.InvariantCulture)}.");
    }

    private static string ResolveValidatedJobOperationId(OpsActionRequest request)
    {
        if (request.HasParameters && (request.ParameterNames.Count != 1
            || !string.Equals(request.ParameterNames[0], "operationId", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.OperationId)))
        {
            throw new OpsActionException("The 'jobs.requeue_stuck' action accepts only a non-empty 'operationId' parameter.");
        }

        if (!string.IsNullOrWhiteSpace(request.OperationId)
            && !string.IsNullOrWhiteSpace(request.Target)
            && !string.Equals(request.OperationId, request.Target, StringComparison.Ordinal))
        {
            throw new OpsActionException("The 'jobs.requeue_stuck' action target and 'operationId' parameter must match.");
        }

        var operationId = !string.IsNullOrWhiteSpace(request.OperationId) ? request.OperationId : request.Target;
        if (string.IsNullOrWhiteSpace(operationId))
        {
            throw new OpsActionException("The 'jobs.requeue_stuck' action requires a non-empty 'operationId'.");
        }

        return operationId.Trim();
    }

    private static async Task<OpsActionOutcome> SetChannelPausedAsync(
        IServiceProvider services,
        OpsActionRequest request,
        bool paused,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Channel) ||
            !AlertChannelNames.TryParse(request.Channel, out var channel))
        {
            throw new OpsActionException(
                $"The '{request.Name}' action requires a valid 'channel' (webhook, websocket, email, digest, aws_sns, azure_eventgrid, slack, microsoft_teams, aws_sqs, azure_eventhub).");
        }

        var store = ResolveDispatchStore(services);
        await store.SetChannelPausedAsync(channel, paused, now, cancellationToken).ConfigureAwait(false);
        var verb = paused ? "Paused" : "Resumed";
        return new OpsActionOutcome(
            "alert-channel",
            channel.ToExternalName(),
            $"{verb} alert delivery channel '{channel.ToExternalName()}'.");
    }

    private static OpsActionOutcome TuneBoundedAdmission(IServiceProvider services, OpsActionRequest request)
    {
        if (request.Limit is not { } limit)
        {
            throw new OpsActionException("The 'db.tune_bounded_admission' action requires an integer 'limit' parameter.");
        }

        var gate = services.GetService<IRuntimeTunableAdmissionGate>()
            ?? throw new OpsActionException("The bounded database admission gate is unavailable for the active data provider.");

        if (!gate.TrySetLimit(limit, out var error))
        {
            throw new OpsActionException(error ?? $"Admission limit {limit.ToString(CultureInfo.InvariantCulture)} is out of range.");
        }

        return new OpsActionOutcome(
            "db-admission",
            "bounded",
            $"Tuned this server task's bounded database admission target to {limit.ToString(CultureInfo.InvariantCulture)} "
            + $"(range [{gate.MinLimit.ToString(CultureInfo.InvariantCulture)}, {gate.MaxLimit.ToString(CultureInfo.InvariantCulture)}]) "
            + $"for {gate.TuneDuration.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes; the configured limit applies again after that.");
    }

    private static async Task<OpsActionOutcome> RestartComposeServiceAsync(
        IServiceProvider services,
        OpsActionRequest request,
        CancellationToken cancellationToken)
    {
        var options = services.GetService<Microsoft.Extensions.Options.IOptions<ComposeExecutorOptions>>()?.Value;
        if (request.Target is not null)
        {
            if (options is null || request.Target != options.TargetId)
                throw new OpsActionException(ComposeExecutorCodes.ScopeViolation);
            var target = await RequireTargetAsync(services, request, cancellationToken).ConfigureAwait(false);
            if (target.TargetId != options.TargetId || target.TargetKind != Honua.Core.Features.ControlPlane.Domain.DeployTargetKind.LocalCompose
                || target.Backend != ComposeDeployBackend.AdapterBackendName)
                throw new OpsActionException(ComposeExecutorCodes.ScopeViolation);
        }
        if (request.Service is not null && (request.Target is null || options is null
            || !new[] { options.ServiceName, options.PostgresService }.Contains(request.Service, StringComparer.Ordinal)))
            throw new OpsActionException(ComposeExecutorCodes.ScopeViolation);
        if (request.HasParameters && (request.ParameterNames.Count != 1 || request.ParameterNames[0] != "service"
            || string.IsNullOrWhiteSpace(request.Service)))
            throw new OpsActionException(ComposeExecutorCodes.ConfigUnsupported);

        var client = services.GetService<IComposeExecutorClient>()
            ?? throw new OpsActionException(ComposeExecutorCodes.ExecutorUnconfigured);
        ComposeExecutorResponse response;
        try
        {
            response = await client.ExecuteAsync(
                    new ComposeExecutorRequest { Op = "restart", Service = request.Service, RequestId = Guid.NewGuid().ToString("N") },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new OpsActionException(ComposeExecutorCodes.ExecutorUnconfigured);
        }

        if (!response.Ok || !response.ReadbackComplete)
        {
            throw new OpsActionException(response.Code ?? ComposeExecutorCodes.ReadbackIncomplete);
        }

        return new OpsActionOutcome("compose", "service", "Restarted the registered Compose service.");
    }

    private static IAlertDispatchStore ResolveDispatchStore(IServiceProvider services)
        => services.GetService<IAlertDispatchStore>()
            ?? throw new OpsActionException("The alert dispatch store is unavailable for the active data provider.");

    // The applier is a singleton but IAuditLog is scoped, so it is resolved from the
    // per-apply scope. The audit event surfaces on the Operate event timeline as an
    // Audit-kind row (the timeline is audit-log-backed), satisfying the audited +
    // operate-timeline-event requirement in one write.
    private static async Task WriteTimelineEventAsync(
        IServiceProvider services,
        string action,
        OpsActionOutcome outcome,
        string changeId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var auditLog = services.GetService<IAuditLog>();
        if (auditLog is null)
        {
            return;
        }

        await auditLog.RecordAsync(
            new AuditEvent
            {
                Timestamp = now,
                EventType = AuditEventType.AdminAction,
                Actor = ActorName,
                ActorType = AuditActorType.System,
                ResourceType = outcome.ResourceType,
                ResourceId = outcome.ResourceId,
                Action = action,
                Outcome = AuditOutcome.Success,
                CorrelationId = changeId,
                Details = outcome.Summary,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct OpsActionOutcome(string ResourceType, string ResourceId, string Summary);

    private static partial class Log
    {
        [LoggerMessage(9410, LogLevel.Information, "Applied ops action {Action} as change {ChangeId}")]
        public static partial void OpsActionApplied(ILogger logger, string action, string changeId);
    }
}
