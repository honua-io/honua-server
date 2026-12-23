// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.ControlPlane.Remediation;

internal sealed class AutoRemediationCandidateOptions
{
    public const string SectionName = "Observability:AutoRemediationCandidates";

    public bool Enabled { get; set; }

    public bool StuckJobRequeueEnabled { get; set; }

    public bool AlertDispatchBacklogDrainEnabled { get; set; }

    [Range(30, 86400)]
    public int StuckJobStaleSeconds { get; set; } = 300;

    [Range(1, 10)]
    public int StuckJobMaxRequeuesPerJob { get; set; } = 2;

    [Range(1, 100)]
    public int StuckJobMaxActionsPerWindow { get; set; } = 5;

    [Range(60, 86400)]
    public int StuckJobWindowSeconds { get; set; } = 900;

    [Range(1, long.MaxValue)]
    public long AlertDrainMinDeadLetterCount { get; set; } = 1;

    [Range(1, 500)]
    public int AlertDrainMaxBatchSize { get; set; } = 50;

    [Range(30, 3600)]
    public int AlertDrainObservationMaxAgeSeconds { get; set; } = 300;

    [Range(1, 20)]
    public int AlertDrainMaxDrainsPerWindow { get; set; } = 2;

    [Range(60, 86400)]
    public int AlertDrainWindowSeconds { get; set; } = 900;
}

internal sealed record AutoRemediationOutcome
{
    public required bool Acted { get; init; }

    public required string Reason { get; init; }

    public required string TargetId { get; init; }

    public int AttemptNumber { get; init; }

    public int AffectedCount { get; init; }

    public string? AuditCorrelationId { get; init; }

    public static AutoRemediationOutcome Refused(string targetId, string reason)
        => new() { Acted = false, Reason = reason, TargetId = targetId };
}

internal sealed record AutoRemediationBudgetRequest
{
    public required string SnapshotKey { get; init; }

    public required string TargetId { get; init; }

    public required DateTimeOffset Now { get; init; }

    public required TimeSpan Window { get; init; }

    public required int MaxPerTarget { get; init; }

    public required int MaxPerWindow { get; init; }

    public bool ResetTargetAttemptsPerWindow { get; init; }
}

internal sealed record AutoRemediationAuditEntry
{
    public required string Action { get; init; }

    public required string ResourceType { get; init; }

    public required string ResourceId { get; init; }

    public required AuditOutcome Outcome { get; init; }

    public required string CorrelationId { get; init; }

    public required string Details { get; init; }

    public required DateTimeOffset Timestamp { get; init; }
}

// Wiring a candidate into a multi-replica hosted loop requires configuring LeaseStore
// so only one replica acts on a target at a time.
internal sealed partial class AutoRemediationGuard(
    IOptionsMonitor<AutoRemediationCandidateOptions> candidateOptions,
    IOptionsMonitor<OpsAutonomyOptions> autonomyOptions,
    TimeProvider timeProvider)
{
    private const string ActorName = "system:ops-remediation-candidate";
    private readonly string _leaseOwner = Guid.NewGuid().ToString("N");

    public IAuditLog? AuditLog { get; init; }

    public IExecutionJobStore? LeaseStore { get; init; }

    public ILogger? Logger { get; init; }

    public AutoRemediationCandidateOptions Options => candidateOptions.CurrentValue;

    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    public string? CheckStuckJobRequeueSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, StuckJobRequeueEnabled: true }
            ? CheckCommonGuards()
            : "candidate-disabled";

    public string? CheckAlertDrainSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, AlertDispatchBacklogDrainEnabled: true }
            ? CheckCommonGuards()
            : "candidate-disabled";

    public Task RecordAuditAsync(AutoRemediationAuditEntry entry, CancellationToken cancellationToken)
    {
        if (AuditLog is null)
        {
            return Task.CompletedTask;
        }

        return AuditLog.RecordAsync(new AuditEvent
        {
            Timestamp = entry.Timestamp,
            EventType = AuditEventType.AdminAction,
            Actor = ActorName,
            ActorType = AuditActorType.System,
            ResourceType = entry.ResourceType,
            ResourceId = entry.ResourceId,
            Action = entry.Action,
            Outcome = entry.Outcome,
            CorrelationId = entry.CorrelationId,
            Details = entry.Details,
        }, cancellationToken);
    }

    public async Task<AutoRemediationOutcome> ExecuteAuditedAsync(
        AutoRemediationExecution execution,
        CancellationToken cancellationToken)
    {
        using var reservation = execution.Reservation;
        var leaseKey = $"ops-remediate:{execution.Action}:{execution.ResourceId}";
        if (LeaseStore is not null && !await LeaseStore.TryAcquireLeaseAsync(
                leaseKey, _leaseOwner, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
        {
            return AutoRemediationOutcome.Refused(execution.ResourceId, "lease-held-by-peer");
        }

        try
        {
            return await ExecuteWithinLeaseAsync(execution, reservation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (LeaseStore is not null)
            {
                await ReleaseLeaseBestEffortAsync(leaseKey).ConfigureAwait(false);
            }
        }
    }

    private async Task<AutoRemediationOutcome> ExecuteWithinLeaseAsync(
        AutoRemediationExecution execution,
        AutoRemediationBudgetTracker.AutoRemediationBudgetReservation reservation,
        CancellationToken cancellationToken)
    {
        int affected;
        try
        {
            affected = await execution.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            reservation.RecordFailure();
            await TryRecordFailureAuditAsync(execution, ex.GetType().Name).ConfigureAwait(false);
            throw;
        }

        if (affected <= 0)
        {
            return AutoRemediationOutcome.Refused(execution.ResourceId, "no-rows-affected");
        }

        var attempt = reservation.RecordSuccess();
        await RecordAuditAsync(execution.BuildAudit(AuditOutcome.Success, execution.FormatSuccessDetails(affected, attempt)), cancellationToken)
            .ConfigureAwait(false);
        return new AutoRemediationOutcome
        {
            Acted = true,
            Reason = execution.SuccessReason,
            TargetId = execution.ResourceId,
            AttemptNumber = attempt,
            AffectedCount = affected,
            AuditCorrelationId = execution.CorrelationId,
        };
    }

    private async Task TryRecordFailureAuditAsync(AutoRemediationExecution execution, string failureClass)
    {
        try
        {
            using var auditTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await RecordAuditAsync(execution.BuildAudit(AuditOutcome.Failure, failureClass), auditTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception auditEx) when (auditEx is not OutOfMemoryException)
        {
            if (Logger is not null)
            {
                AuditFailureWriteFailed(Logger, execution.Action, auditEx.GetType().Name);
            }
        }
    }

    private async Task ReleaseLeaseBestEffortAsync(string leaseKey)
    {
        try
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await LeaseStore!.ReleaseLeaseAsync(leaseKey, _leaseOwner, releaseTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Logger is not null)
            {
                LeaseReleaseFailed(Logger, leaseKey, ex.GetType().Name);
            }
        }
    }

    private string? CheckCommonGuards()
    {
        var autonomy = autonomyOptions.CurrentValue;
        if (!autonomy.Enabled || autonomy.KillSwitchEnabled)
        {
            return "autonomy-kill-switch";
        }

        return AuditLog is null ? "audit-log-unavailable" : null;
    }

    [LoggerMessage(
        EventId = 8434,
        Level = LogLevel.Warning,
        Message = "Could not record failure audit for auto-remediation candidate {Action} ({FailureClass}).")]
    private static partial void AuditFailureWriteFailed(ILogger logger, string action, string failureClass);

    [LoggerMessage(
        EventId = 8436,
        Level = LogLevel.Warning,
        Message = "Could not release lease {LeaseKey} after auto-remediation candidate run ({FailureClass}).")]
    private static partial void LeaseReleaseFailed(ILogger logger, string leaseKey, string failureClass);
}

internal sealed record AutoRemediationExecution
{
    public required string Action { get; init; }
    public required string ResourceType { get; init; }
    public required string ResourceId { get; init; }
    public required string CorrelationId { get; init; }
    public required string SuccessReason { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required AutoRemediationBudgetTracker.AutoRemediationBudgetReservation Reservation { get; init; }
    public required Func<CancellationToken, Task<int>> RunAsync { get; init; }
    public required Func<int, int, string> FormatSuccessDetails { get; init; }

    public AutoRemediationAuditEntry BuildAudit(AuditOutcome outcome, string details) => new()
    {
        Action = Action,
        ResourceType = ResourceType,
        ResourceId = ResourceId,
        Outcome = outcome,
        CorrelationId = CorrelationId,
        Details = details,
        Timestamp = Timestamp,
    };
}
