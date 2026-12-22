// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.MultiTenancy;
using IOperationExecutor = Honua.Core.Features.Operations.Abstractions.IOperationExecutor;

namespace Honua.Server.Features.Operations;

// Brings an approved proposal to the outcome of the operation it started. The operation instance is the
// authority; a proposal whose instance cannot say what happened fails with an unknown outcome.
internal sealed partial class ApprovedProposalReconciliation(
    IOperationProposalStore proposalStore,
    TimeProvider clock,
    ILogger logger)
{
    // An approval request can still be executing its operation, so only a much older claim is abandoned.
    internal static readonly TimeSpan AbandonedAge = TimeSpan.FromHours(1);

    // The approving request writes the proposal right after the instance finishes; leave it time to do so.
    internal static readonly TimeSpan ApprovalWriteGrace = TimeSpan.FromMinutes(5);

    internal const string OutcomeUnknown =
        "The server lost track of this approved change, so its outcome is unknown. Check the affected resources before proposing it again.";

    internal const string Actor = "operation-proposal-janitor";

    // Scoped to the one proposal this instance reconciles.
    internal required IServiceProvider Services { get; init; }

    internal static bool Applies(OperationProposal proposal)
        => proposal.Status is OperationProposalStatus.Executing
            or OperationProposalStatus.Submitted
            or OperationProposalStatus.Reconciling;

    internal async Task ReconcileAsync(string proposalId, CancellationToken cancellationToken)
    {
        var instances = Services.GetService<IOperationInstanceStore>();
        var proposal = await proposalStore.GetAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (instances is null || proposal is null || !Applies(proposal))
        {
            return;
        }

        var instance = proposal.Audit.OperationInstanceId is { Length: > 0 } instanceId
            ? await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false)
            : null;
        if (instance is not null && SettledStatus(instance.Status) is { } settled)
        {
            await SettleFromInstanceAsync(proposal, (instance, settled), cancellationToken).ConfigureAwait(false);
        }
        else if (proposal.UpdatedAt <= clock.GetUtcNow() - AbandonedAge)
        {
            await RecoverAsync(proposal, instance, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SettleFromInstanceAsync(
        OperationProposal proposal,
        (OperationHandle Instance, OperationProposalStatus Status) outcome,
        CancellationToken cancellationToken)
    {
        var graceStart = clock.GetUtcNow() - ApprovalWriteGrace;
        if (proposal.Status == OperationProposalStatus.Executing
            && (proposal.UpdatedAt > graceStart || outcome.Instance.UpdatedAt > graceStart))
        {
            return;
        }

        var settled = Settle(proposal, outcome.Status, FailureReason(outcome.Instance)) with
        {
            ExecutionOperationId = outcome.Instance.JobId ?? proposal.ExecutionOperationId,
        };
        await WriteAsync(settled, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecoverAsync(OperationProposal proposal, OperationHandle? instance, CancellationToken cancellationToken)
    {
        var tracked = instance is null
            ? null
            : await TrackBackendJobAsync(proposal, instance, cancellationToken).ConfigureAwait(false);
        if (tracked is null)
        {
            await AbandonAsync(proposal, instance, cancellationToken).ConfigureAwait(false);
        }
        else if (proposal.Status == OperationProposalStatus.Executing)
        {
            var submitted = proposal with
            {
                Status = OperationProposalStatus.Submitted,
                ExecutionOperationId = tracked.JobId,
                ResolvedAt = proposal.ResolvedAt ?? clock.GetUtcNow(),
            };
            await WriteAsync(submitted, cancellationToken).ConfigureAwait(false);
        }
    }

    // Returns the instance once it follows a backend job, or null when no job for this proposal is known.
    private async Task<OperationHandle?> TrackBackendJobAsync(
        OperationProposal proposal,
        OperationHandle instance,
        CancellationToken cancellationToken)
    {
        if (instance.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
            && !string.IsNullOrWhiteSpace(instance.JobId))
        {
            return instance;
        }

        var jobId = proposal.Kind == OperationClass.Deploy
            ? await FindDeployJobAsync(proposal, instance, cancellationToken).ConfigureAwait(false)
            : proposal.ExecutionOperationId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return null;
        }

        // The queued-operation reconciler follows the job from here.
        var queued = instance with
        {
            Status = OperationHandleStatus.Queued,
            JobId = jobId,
            UpdatedAt = clock.GetUtcNow(),
        };
        await WriteInstanceAsync(queued, cancellationToken).ConfigureAwait(false);
        return queued;
    }

    // The approval claim records the id a restore would use; any other deploy derives its id from its key. Either
    // is known before the deploy starts, so only the backend can say whether one of them exists. A caller's key
    // can name another proposal's deploy, so only a key of this proposal's own identifies its deploy.
    private async Task<string?> FindDeployJobAsync(
        OperationProposal proposal,
        OperationHandle instance,
        CancellationToken cancellationToken)
    {
        var ownJobId = ApprovedExecutionKey.For(proposal) == proposal.ProposalId
            ? DeployWorkflowService.CreateOperationId(proposal.ProposalId)
            : null;
        string?[] candidates = [proposal.ExecutionOperationId, ownJobId];
        foreach (var jobId in candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate)))
        {
            if (await BackendKnowsJobAsync(instance with { JobId = jobId }, cancellationToken).ConfigureAwait(false))
            {
                return jobId;
            }
        }

        return null;
    }

    private async Task<bool> BackendKnowsJobAsync(OperationHandle instance, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(instance.TenantId))
        {
            Services.GetRequiredService<RequestTenantContext>().Set(instance.TenantId, TenantContextSource.Default);
        }

        var executor = Services.GetServices<IOperationExecutor>()
            .SingleOrDefault(candidate => string.Equals(candidate.OperationId, instance.OperationId, StringComparison.Ordinal));

        // An executor answers with the status it was given when its backend has no record of the job.
        return executor is not null
            && (await executor.GetStatusAsync(
                    instance with { Status = OperationHandleStatus.Indeterminate },
                    cancellationToken).ConfigureAwait(false))
                .Status != OperationHandleStatus.Indeterminate;
    }

    private async Task AbandonAsync(OperationProposal proposal, OperationHandle? instance, CancellationToken cancellationToken)
    {
        if (instance is not null)
        {
            await WriteInstanceAsync(
                instance with
                {
                    Status = OperationHandleStatus.Indeterminate,
                    Reason = OutcomeUnknown,
                    UpdatedAt = clock.GetUtcNow(),
                },
                cancellationToken).ConfigureAwait(false);
        }

        await WriteAsync(Settle(proposal, OperationProposalStatus.Failed, OutcomeUnknown), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task WriteInstanceAsync(OperationHandle instance, CancellationToken cancellationToken)
    {
        if (!await Services.GetRequiredService<IOperationInstanceStore>()
                .TrySetAsync(instance, instance.Version, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The operation instance changed while its proposal was being reconciled.");
        }
    }

    private OperationProposal Settle(OperationProposal proposal, OperationProposalStatus status, string? reason)
        => proposal with
        {
            Status = status,
            ResolutionReason = reason,
            ResolvedAt = proposal.ResolvedAt ?? clock.GetUtcNow(),
            ResolvedBy = proposal.ResolvedBy ?? Actor,
        };

    private async Task WriteAsync(OperationProposal proposal, CancellationToken cancellationToken)
    {
        var auditId = await Services.GetRequiredService<IAuditLog>().RecordAsync(new AuditEvent
        {
            Timestamp = clock.GetUtcNow(),
            EventType = AuditEventType.AdminAction,
            Actor = Actor,
            ActorType = AuditActorType.System,
            ResourceType = "operation_proposal",
            ResourceId = proposal.ProposalId,
            Action = "operation.proposal.reconciled",
            Outcome = proposal.Status is OperationProposalStatus.Succeeded or OperationProposalStatus.Submitted
                ? AuditOutcome.Success
                : AuditOutcome.Failure,
            CorrelationId = proposal.Audit.CorrelationId ?? proposal.ProposalId,
            Details = $"operationInstanceId={proposal.Audit.OperationInstanceId};kind={proposal.Kind};status={proposal.Status}",
        }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auditId))
        {
            throw new InvalidOperationException("The proposal reconciliation could not be audited.");
        }

        var reconciled = proposal with { UpdatedAt = clock.GetUtcNow() };
        if (await proposalStore.TrySetAsync(reconciled, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            Log.Reconciled(logger, proposal.ProposalId, proposal.Status.ToString(), auditId);
        }
    }

    // Null while the operation is still accepted, queued or running.
    private static OperationProposalStatus? SettledStatus(OperationHandleStatus status) => status switch
    {
        OperationHandleStatus.Completed => OperationProposalStatus.Succeeded,
        OperationHandleStatus.Cancelled => OperationProposalStatus.Cancelled,
        OperationHandleStatus.Failed or OperationHandleStatus.Indeterminate or OperationHandleStatus.Denied
            or OperationHandleStatus.Rejected or OperationHandleStatus.DryRunRequired => OperationProposalStatus.Failed,
        _ => null,
    };

    private static string? FailureReason(OperationHandle instance)
        => instance.Status == OperationHandleStatus.Completed
            ? null
            : instance.Reason ?? $"The approved operation ended as {instance.Status}.";

    private static partial class Log
    {
        [LoggerMessage(7433, LogLevel.Information, "Reconciled approved proposal '{ProposalId}' to {Status} with audit '{AuditId}'")]
        public static partial void Reconciled(ILogger logger, string proposalId, string status, string auditId);
    }
}
