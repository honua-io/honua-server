// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;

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
        => proposal.PendingReconciliationAudit is not null
            || proposal.Status is OperationProposalStatus.Executing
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

        if (proposal.PendingReconciliationAudit is not null)
        {
            await FlushPendingAuditAsync(proposal, cancellationToken).ConfigureAwait(false);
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
            ? await FindDeployJobAsync(proposal, cancellationToken).ConfigureAwait(false)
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

    // The approval claim records the id a restore would use; any other deploy derives its id from its key. Both are
    // known before the deploy starts, so only the stored workflow says whether it did. A key can name another
    // proposal's deploy, so a workflow found by key must also name this proposal.
    private async Task<string?> FindDeployJobAsync(OperationProposal proposal, CancellationToken cancellationToken)
    {
        if (Services.GetService<IWorkflowOperationStore>() is not { } workflows)
        {
            return null;
        }

        if (proposal.ExecutionOperationId is { Length: > 0 } recordedId
            && await workflows.GetAsync(recordedId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return recordedId;
        }

        var derivedId = DeployWorkflowService.CreateOperationId(ApprovedExecutionKey.For(proposal));
        var workflow = await workflows.GetAsync(derivedId, cancellationToken).ConfigureAwait(false);
        return workflow?.Audit.ProposalId == proposal.ProposalId ? derivedId : null;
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
        var now = clock.GetUtcNow();
        var pendingAudit = new PendingOperationAudit
        {
            Actor = Actor,
            ResourceType = "operation_proposal",
            ResourceId = proposal.ProposalId,
            Action = "operation.proposal.reconciled",
            Outcome = proposal.Status is OperationProposalStatus.Succeeded or OperationProposalStatus.Submitted
                ? AuditOutcome.Success
                : AuditOutcome.Failure,
            CorrelationId = proposal.Audit.CorrelationId ?? proposal.ProposalId,
            Details = $"operationInstanceId={proposal.Audit.OperationInstanceId};kind={proposal.Kind};status={proposal.Status}",
            OccurredAt = now,
            RetryUntil = now + QueuedOperationReconciler.AuditRetryWindow,
        };
        var reconciled = proposal with { UpdatedAt = now, PendingReconciliationAudit = pendingAudit };
        if (!await proposalStore.TrySetAsync(reconciled, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await FlushPendingAuditAsync(reconciled with { Version = proposal.Version + 1 }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task FlushPendingAuditAsync(OperationProposal proposal, CancellationToken cancellationToken)
    {
        var pending = proposal.PendingReconciliationAudit;
        if (pending is null)
        {
            return;
        }

        if (clock.GetUtcNow() > pending.RetryUntil)
        {
            await proposalStore.TrySetAsync(proposal with { PendingReconciliationAudit = null }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var auditId = await TryRecordProposalAuditAsync(pending, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auditId))
        {
            return;
        }

        if (await proposalStore.TrySetAsync(proposal with { PendingReconciliationAudit = null }, cancellationToken: cancellationToken)
                .ConfigureAwait(false))
        {
            Log.Reconciled(logger, proposal.ProposalId, proposal.Status.ToString(), auditId);
        }
    }

    private async Task<string?> TryRecordProposalAuditAsync(
        PendingOperationAudit pending,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Services.GetRequiredService<IAuditLog>().RecordAsync(new AuditEvent
            {
                Timestamp = pending.OccurredAt,
                EventType = AuditEventType.AdminAction,
                Actor = pending.Actor,
                ActorType = AuditActorType.System,
                ResourceType = pending.ResourceType,
                ResourceId = pending.ResourceId,
                Action = pending.Action,
                Outcome = pending.Outcome,
                CorrelationId = pending.CorrelationId,
                Details = pending.Details,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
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
