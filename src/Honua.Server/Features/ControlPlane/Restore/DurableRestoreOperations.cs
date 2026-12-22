// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Coordination;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal sealed class DurableRestoreQueue(IWorkflowOperationStore store, IOperationProposalStore proposals)
{
    public async Task<string> EnqueueAsync(OperationGatewayRequest request, string payload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RequestedBy) || string.IsNullOrWhiteSpace(request.ApprovedBy)
            || string.IsNullOrWhiteSpace(request.ApprovedProposalId))
        {
            throw new InvalidOperationException("A durable human approval must authorize the restore.");
        }

        // The gateway persists a fresh nonce when it claims approval. Read it back rather
        // than deriving identity from a caller key shared by later operations or other cells.
        var proposal = await proposals.GetAsync(request.ApprovedProposalId!, cancellationToken).ConfigureAwait(false);
        if (proposal?.Kind != OperationClass.Deploy || string.IsNullOrWhiteSpace(proposal.ExecutionOperationId)
            || !OperationHumanApprovalEvidenceValidation.MatchesExecutionRequest(proposal, request, payload))
        {
            throw new InvalidOperationException("The restore must match its durable approval claim.");
        }
        var id = proposal.ExecutionOperationId;
        if (proposal.Status != OperationProposalStatus.Executing
            && await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException("The restore approval has not been claimed for execution.");
        }
        var now = DateTimeOffset.UtcNow;
        var record = new WorkflowOperationRecord
        {
            OperationId = id,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Submitted,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Approved restore queued.",
            Audit = new OperationAuditInfo
            {
                OperationInstanceId = request.OperationInstanceId,
                RequestedBy = request.RequestedBy,
                ApprovedBy = request.ApprovedBy,
                ProposalId = request.ApprovedProposalId,
                IdempotencyKey = id,
                CorrelationId = request.CorrelationId,
                Reason = request.Reason,
                TenantId = request.TenantId
            },
            PreMigrationRestore = new PreMigrationRestoreContext
            {
                Payload = payload,
                Phase = "queued",
                ApprovedBy = request.ApprovedBy
            }
        };
        if (await store.TryCreateAsync(record, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return id;
        }

        var existing = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        // Checkpoints may enrich their payload after enqueue; the sealed proposal above
        // remains the authority for validating an identical approved replay.
        var existingContext = existing?.PreMigrationRestore;
        if (existing?.Kind != WorkflowOperationKind.PreMigrationRestore
            || existingContext is null
            || existingContext.ApprovedBy != request.ApprovedBy
            || existing.Audit.RequestedBy != request.RequestedBy
            || existing.Audit.ProposalId != request.ApprovedProposalId
            || existing.Audit.OperationInstanceId != request.OperationInstanceId)
        {
            throw new InvalidOperationException("The restore checkpoint belongs to a different approval.");
        }
        return id;
    }

    internal static string CreateId() => $"restore-{Guid.NewGuid():N}";

    public async Task<OperationBackendStatus?> GetStatusAsync(string id, CancellationToken cancellationToken)
    {
        var operation = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (operation?.Kind != WorkflowOperationKind.PreMigrationRestore) return null;
        return new OperationBackendStatus
        {
            State = operation.Status switch
            {
                WorkflowOperationStatus.Succeeded => OperationBackendState.Succeeded,
                WorkflowOperationStatus.Failed => OperationBackendState.Failed,
                WorkflowOperationStatus.ManualInterventionRequired => OperationBackendState.Indeterminate,
                WorkflowOperationStatus.Submitted => OperationBackendState.Queued,
                _ => OperationBackendState.Running
            },
            Reason = operation.ErrorMessage
        };
    }
}

internal interface IPreMigrationRestoreReconciler
{
    Task ReconcileAsync(string id, CancellationToken cancellationToken);
}

internal sealed partial class DurableRestoreWorker(
    IWorkflowOperationStore store,
    IOperationProposalStore proposals,
    PreMigrationRestoreCoordinator coordinator,
    DeployOperationExecutor deploy,
    DurableRestoreCompletionVerifier verifier,
    IPreMigrationRestoreAudit audit,
    ILogger<DurableRestoreWorker> logger,
    IOptionsMonitor<ControlPlaneOptions>? controlPlane = null,
    IComposeExecutorClient? compose = null,
    PollWakeSignal<IWorkflowOperationStore>? wake = null) : BackgroundService, IPreMigrationRestoreReconciler
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly IdlePollPacer _pacer = new(wake);
    private const string CellOwnerId = RestoreDeployAdmission.CellOwnerId;
    private readonly string _owner = $"restore:{Environment.MachineName}:{Guid.NewGuid():N}";

    public async Task ReconcileAsync(string id, CancellationToken cancellationToken)
    {
        if (!await store.TryAcquireLeaseAsync(id, _owner, Lease, cancellationToken).ConfigureAwait(false)) return;
        using var lostLease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = RenewAsync(id, lostLease);
        var passInterrupted = false;
        try
        {
            var record = await store.GetAsync(id, lostLease.Token).ConfigureAwait(false);
            if (record?.Kind != WorkflowOperationKind.PreMigrationRestore || record.PreMigrationRestore is null
                || record.Status is WorkflowOperationStatus.Succeeded or WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired) return;
            var context = record.PreMigrationRestore;
            if (context.Phase is "acting" or "submitting-rds")
            {
                await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            var proposal = string.IsNullOrWhiteSpace(record.Audit.ProposalId)
                ? null : await proposals.GetAsync(record.Audit.ProposalId, lostLease.Token).ConfigureAwait(false);
            if (context.Phase is "awaiting-local-deploy" or "awaiting-rds" or "awaiting-compatible-deploy" or "awaiting-deploy"
                && (proposal is null || !MatchesResumedApproval(proposal, record)))
            {
                await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (context.Phase == "awaiting-local-deploy")
            {
                await CompleteLocalAsync(record, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (context.Phase == "awaiting-rds")
            {
                await ResumeRdsAsync(record, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (context.Phase == "awaiting-compatible-deploy")
            {
                await CompleteCompatibleAsync(record, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (context.Phase == "awaiting-deploy")
            {
                await CompleteAsync(record, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (context.Phase != "queued")
            {
                await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (proposal is { Status: OperationProposalStatus.Executing } &&
                DateTimeOffset.UtcNow - record.CreatedAt > TimeSpan.FromMinutes(5))
            {
                // The delay avoids racing the live gateway's submission checkpoint.
                if (!MatchesQueuedApproval(proposal, record))
                {
                    await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                    return;
                }
                var recovered = proposal with
                {
                    Status = OperationProposalStatus.Submitted,
                    ResolvedAt = DateTimeOffset.UtcNow
                };
                if (!await proposals.TrySetAsync(recovered, cancellationToken: lostLease.Token).ConfigureAwait(false)) return;
                proposal = await proposals.GetAsync(proposal.ProposalId, lostLease.Token).ConfigureAwait(false);
            }
            if (proposal is null || proposal.Status is not (OperationProposalStatus.Submitted or OperationProposalStatus.Reconciling)
                || !MatchesQueuedApproval(proposal, record))
            {
                if (DateTimeOffset.UtcNow - record.CreatedAt > TimeSpan.FromMinutes(5))
                    await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            var payload = DeployExecutionPayload.Parse(context.Payload);
            if (payload is null)
            {
                await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            var local = controlPlane?.CurrentValue.DeployTargets.Any(target =>
                target.TargetKind == DeployTargetKind.LocalCompose &&
                string.Equals(target.TargetId, payload.TargetId, StringComparison.Ordinal)) == true;
            if (local)
            {
                if (!await ClaimCellAsync(id, lostLease.Token).ConfigureAwait(false)) return;
                await StartLocalAsync(record, payload, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (!payload.Rollback)
            {
                await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
                return;
            }
            if (!await ClaimCellAsync(id, lostLease.Token).ConfigureAwait(false)) return;
            var acting = record with
            {
                Status = WorkflowOperationStatus.Reconciling,
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Restoring and verifying the backup.",
                PreMigrationRestore = context with { Phase = "acting" }
            };
            if (!await store.TrySetAsync(acting, cancellationToken: lostLease.Token).ConfigureAwait(false)) return;
            acting = await store.GetAsync(id, lostLease.Token).ConfigureAwait(false) ?? throw new InvalidOperationException("Restore checkpoint disappeared.");
            var request = ExecutionRequest(acting);
            var startedAudit = await audit.AppendAsync(new PreMigrationRestoreAuditLine
            {
                Time = DateTimeOffset.UtcNow,
                Op = "rollback",
                RequestId = acting.Audit.CorrelationId,
                Image = payload.DesiredRevision,
                BackupId = payload.BackupId,
                Ok = false,
                Code = "restore-in-progress",
                OperationId = id
            }, lostLease.Token).ConfigureAwait(false);
            if (!startedAudit)
            {
                await FailAsync(acting, PreMigrationRestoreCodes.AuditFailed, lostLease.Token).ConfigureAwait(false);
                return;
            }
            var starter = new CheckpointStarter(store, deploy, verifier, acting);
            var completion = await coordinator.ExecuteAsync(payload, request, starter, lostLease.Token).ConfigureAwait(false);
            var latest = await store.GetAsync(id, lostLease.Token).ConfigureAwait(false);
            if (latest?.PreMigrationRestore?.Phase is "awaiting-rds" or "awaiting-deploy" or "awaiting-compatible-deploy") return;
            if (latest is null) return;
            if (ReaderIncompatibleRestorePolicy.IsReportedSuccess(completion))
                await FinishAsync(latest, WorkflowOperationStatus.Succeeded, null, lostLease.Token).ConfigureAwait(false);
            else
                await FailAsync(latest, completion.Code ?? PreMigrationRestoreCodes.RestoreIncomplete, lostLease.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lostLease.IsCancellationRequested)
        {
            passInterrupted = true;
            Log.ReconcileCancelled(logger, id);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            passInterrupted = true;
            await HandleReconcileExceptionAsync(id, ex).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (!passInterrupted) await ClearTransientFailureAsync(id).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseLeaseAsync(id, lostLease, renewal).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleReconcileExceptionAsync(string id, Exception ex)
    {
        Log.ReconcileFailed(logger, ex.GetType().Name);
        var record = await store.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
        if (record is null || IsSettled(record))
        {
            return;
        }

        // The cell stays claimed while a restore waits, so the retries are bounded. A queued restore has
        // changed nothing yet and fails at once.
        if (record.PreMigrationRestore?.Phase is "awaiting-local-deploy"
                or "awaiting-rds"
                or "awaiting-compatible-deploy"
                or "awaiting-deploy"
            && ReleaseReconciliationTransientErrors.MayRetry(ex, record))
        {
            await ReleaseReconciliationTransientErrors.RecordDeferralAsync(store, record, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await FailAsync(record, PreMigrationRestoreCodes.ProviderFailed, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool IsSettled(WorkflowOperationRecord record)
        => record.Status is WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.ManualInterventionRequired;

    private async Task ClearTransientFailureAsync(string id)
    {
        try
        {
            var record = await store.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (record is { TransientFailureSince: not null } && !IsSettled(record))
            {
                await store.TrySetAsync(record with { TransientFailureSince = null }).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ReleaseReconciliationTransientErrors.IsTransient(ex))
        {
            Log.ReconcileFailed(logger, ex.GetType().Name);
        }
    }

    private async Task ReleaseLeaseAsync(string id, CancellationTokenSource lostLease, Task renewal)
    {
        await lostLease.CancelAsync().ConfigureAwait(false);
        try
        {
            await renewal.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.RenewalCancelled(logger, id);
        }
        await store.ReleaseLeaseAsync(id, _owner, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool MatchesQueuedApproval(OperationProposal proposal, WorkflowOperationRecord record) =>
        proposal.ExecutionOperationId == record.OperationId
        && OperationHumanApprovalEvidenceValidation.MatchesExecutionRequest(
            proposal, ExecutionRequest(record), record.PreMigrationRestore!.Payload);

    private static bool MatchesResumedApproval(OperationProposal proposal, WorkflowOperationRecord record)
    {
        if (proposal.ExecutionOperationId != record.OperationId
            || proposal.Plan.ExecutionPayload is not { } approvedPayload
            || !OperationHumanApprovalEvidenceValidation.MatchesExecutionRequest(proposal, ExecutionRequest(record), approvedPayload))
            return false;
        if (record.PreMigrationRestore!.Payload == approvedPayload) return true;

        var checkpoint = DeployExecutionPayload.Parse(record.PreMigrationRestore.Payload);
        // Local forward convergence records the observed baseline after approval and before submission.
        return record.PreMigrationRestore.Phase == "awaiting-local-deploy"
            && checkpoint is not null
            && OperationHumanApprovalEvidenceValidation.MatchesObservedForwardDeploy(approvedPayload, checkpoint);
    }

    private static OperationGatewayRequest ExecutionRequest(WorkflowOperationRecord record) => new()
    {
        Kind = OperationClass.Deploy,
        RequestedBy = record.Audit.RequestedBy,
        ApprovedBy = record.PreMigrationRestore!.ApprovedBy,
        ApprovedProposalId = record.Audit.ProposalId,
        OperationInstanceId = record.Audit.OperationInstanceId,
        IdempotencyKey = record.OperationId,
        CorrelationId = record.Audit.CorrelationId,
        Reason = record.Audit.Reason,
        TenantId = record.Audit.TenantId,
    };

    private async Task StartLocalAsync(WorkflowOperationRecord record, DeployExecutionPayload payload, CancellationToken cancellationToken)
    {
        if (!payload.Rollback)
        {
            if (compose is null) throw new InvalidOperationException("Compose executor is unavailable.");
            var prior = await compose.ExecuteAsync(new ComposeExecutorRequest { Op = "status", RequestId = record.OperationId }, cancellationToken).ConfigureAwait(false);
            if (!prior.Ok || !prior.ReadbackComplete || !ComposeExecutorRules.IsImmutableImage(prior.RunningImage))
                throw new InvalidOperationException("The prior image could not be verified.");
            payload = payload with { CurrentRevision = prior.RunningImage };
            await deploy.RecordInstalledRevisionAsync(payload.TargetId, prior.RunningImage!, record,
                cancellationToken).ConfigureAwait(false);
        }
        var workflowId = DeployWorkflowService.CreateOperationId(record.OperationId);
        var checkpoint = record with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Waiting for the local deployment and its protection window.",
            PreMigrationRestore = record.PreMigrationRestore! with { Phase = "awaiting-local-deploy", DeployOperationId = workflowId, Payload = payload.Serialize() }
        };
        if (!await store.TrySetAsync(checkpoint, cancellationToken: cancellationToken).ConfigureAwait(false)) return;
        await SubmitLocalAsync(checkpoint, cancellationToken).ConfigureAwait(false);
    }

    private async Task SubmitLocalAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        if (!string.Equals(checkpoint.DeployOperationId, DeployWorkflowService.CreateOperationId(record.OperationId), StringComparison.Ordinal))
            throw new InvalidOperationException("Deploy checkpoint identity is inconsistent.");
        var request = ExecutionRequest(record);
        var actual = await deploy.ExecuteRestoreAsync(request, checkpoint.Payload, record.OperationId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, checkpoint.DeployOperationId, StringComparison.Ordinal))
            throw new InvalidOperationException("Deploy operation did not match the saved checkpoint.");
    }

    private async Task CompleteLocalAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var payload = DeployExecutionPayload.Parse(checkpoint.Payload);
        if (payload is null || string.IsNullOrWhiteSpace(checkpoint.DeployOperationId) || compose is null)
        {
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        var workflow = await deploy.GetWorkflowAsync(checkpoint.DeployOperationId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || workflow.Status is WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval)
        {
            // The checkpoint was saved before any backend call. Re-create or submit only
            // the deterministic workflow; its own lease fences concurrent reconciliation.
            await SubmitLocalAsync(record, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (workflow.Status is not (WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded))
        {
            await FailLocalDeployAsync(record, workflow, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (workflow.Status != WorkflowOperationStatus.Succeeded) return;
        var observed = await compose.ExecuteAsync(new ComposeExecutorRequest
        {
            Op = "status",
            Image = payload.DesiredRevision,
            RequestId = checkpoint.DeployOperationId,
            RequireAudit = true
        }, cancellationToken).ConfigureAwait(false);
        var valid = observed.Ok && observed.ReadbackComplete &&
            string.Equals(observed.RunningImage, payload.DesiredRevision, StringComparison.Ordinal);
        await FinishAsync(record, valid ? WorkflowOperationStatus.Succeeded : WorkflowOperationStatus.Failed,
            valid ? null : PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
    }

    private async Task ResumeRdsAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var payload = DeployExecutionPayload.Parse(checkpoint.Payload);
        if (payload is null || checkpoint.ExpectedSchema is null || string.IsNullOrWhiteSpace(checkpoint.RestoredInstanceId) ||
            string.IsNullOrWhiteSpace(checkpoint.RestoredResourceId))
        {
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!await ClaimCellAsync(record.OperationId, cancellationToken).ConfigureAwait(false)) return;
        var request = ExecutionRequest(record);
        var starter = new CheckpointStarter(store, deploy, verifier, record);
        var completion = await coordinator.ResumeCloudAsync(payload, request, starter, checkpoint.RestoredInstanceId,
            checkpoint.RestoredResourceId, checkpoint.ExpectedSchema.Value, record.UpdatedAt, cancellationToken).ConfigureAwait(false);
        if (completion.Code == "restore-pending") return;
        var latest = await store.GetAsync(record.OperationId, cancellationToken).ConfigureAwait(false);
        if (latest?.PreMigrationRestore?.Phase is "awaiting-deploy" or "awaiting-compatible-deploy") return;
        if (latest is not null)
            await FailAsync(latest, completion.Code ?? PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
    }

    // A short operation-store lease serializes updates to the durable owner record. The owner survives
    // process replacement and remains held until the full deploy and readback have succeeded.
    // Terminal owners are reclaimable only after any child deployment is also terminal.
    internal async Task<bool> ClaimCellAsync(string id, CancellationToken cancellationToken)
    {
        if (!await store.TryAcquireLeaseAsync(CellOwnerId, _owner, Lease, cancellationToken).ConfigureAwait(false)) return false;
        try
        {
            var owner = await store.GetAsync(CellOwnerId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(owner?.CurrentPhase, id, StringComparison.Ordinal))
            {
                var activeDeploys = await store.ListActiveAsync(WorkflowOperationKind.Deploy, cancellationToken).ConfigureAwait(false);
                if (activeDeploys.Any(operation => operation.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.RollbackRequested)) return false;
            }
            if (owner is null)
            {
                var now = DateTimeOffset.UtcNow;
                return await store.TryCreateAsync(new WorkflowOperationRecord
                {
                    OperationId = CellOwnerId,
                    Kind = WorkflowOperationKind.PreMigrationRestore,
                    Status = WorkflowOperationStatus.Succeeded,
                    CreatedAt = now,
                    UpdatedAt = now,
                    CurrentPhase = id
                }, RestoreDeployAdmission.OwnerRetention, cancellationToken).ConfigureAwait(false);
            }
            if (string.Equals(owner.CurrentPhase, id, StringComparison.Ordinal)) return true;
            WorkflowOperationRecord? previous = null;
            if (!string.IsNullOrEmpty(owner.CurrentPhase))
            {
                previous = await store.GetAsync(owner.CurrentPhase, cancellationToken).ConfigureAwait(false);
                if (!await RestoreDeployAdmission.CanReleaseOwnerAsync(store, previous, cancellationToken).ConfigureAwait(false)) return false;
            }
            var claimed = await store.TrySetAsync(owner with { CurrentPhase = id, UpdatedAt = DateTimeOffset.UtcNow },
                RestoreDeployAdmission.OwnerRetention, cancellationToken).ConfigureAwait(false);
            if (claimed && previous?.Status == WorkflowOperationStatus.Failed)
                RestoreDeployAdmission.LogFailedOwnerReleased(logger, previous.OperationId);
            return claimed;
        }
        finally
        {
            await store.ReleaseLeaseAsync(CellOwnerId, _owner, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task CompleteCompatibleAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var payload = DeployExecutionPayload.Parse(checkpoint.Payload);
        if (payload is null || string.IsNullOrWhiteSpace(checkpoint.DeployOperationId))
        {
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        var workflow = await deploy.GetWorkflowAsync(checkpoint.DeployOperationId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || workflow.Status is not (WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded))
        {
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (workflow.Status != WorkflowOperationStatus.Succeeded) return;
        var decision = await coordinator.AssessAsync(payload, cancellationToken).ConfigureAwait(false);
        var code = decision.Kind != RestoreDecisionKind.NotRequired
            ? PreMigrationRestoreCodes.ReadbackIncomplete
            : await verifier.VerifyCompatibleAsync(record, payload, cancellationToken).ConfigureAwait(false);
        await FinishAsync(record, code is null ? WorkflowOperationStatus.Succeeded : WorkflowOperationStatus.Failed,
            code, cancellationToken).ConfigureAwait(false);
    }

    private async Task CompleteAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var payload = DeployExecutionPayload.Parse(checkpoint.Payload);
        if (payload is null || checkpoint.ExpectedSchema is null || string.IsNullOrWhiteSpace(checkpoint.DeployOperationId))
        {
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        var workflow = await deploy.GetWorkflowAsync(checkpoint.DeployOperationId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || workflow.Status is not (WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded))
        {
            // A crash before actual submission cannot be retried blindly.
            await FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken).ConfigureAwait(false);
            return;
        }
        // Succeeded is emitted only after the workflow's entire post-activation protection window.
        if (workflow.Status != WorkflowOperationStatus.Succeeded) return;
        var code = await verifier.VerifyAsync(record, payload, checkpoint.ExpectedSchema.Value, cancellationToken).ConfigureAwait(false);
        await FinishAsync(record, code is null ? WorkflowOperationStatus.Succeeded : WorkflowOperationStatus.Failed,
            code, cancellationToken).ConfigureAwait(false);
    }

    // A contract-gate refusal applied nothing and restarted the prior, so report the gate itself,
    // with the refused scripts and nonce as the phase a new proposal copies.
    private Task FailLocalDeployAsync(WorkflowOperationRecord record, WorkflowOperationRecord workflow, CancellationToken cancellationToken)
        => workflow is { Status: WorkflowOperationStatus.Failed, CurrentPhase: ComposeExecutorCodes.ContractApprovalRequired }
            ? WriteFinishAsync(record with
            {
                Status = WorkflowOperationStatus.Failed,
                CurrentPhase = workflow.ErrorMessage ?? AttentionPhase,
                ErrorMessage = ComposeExecutorCodes.ContractApprovalRequired
            }, cancellationToken)
            : FailAsync(record, PreMigrationRestoreCodes.RestoreIncomplete, cancellationToken);

    private Task FailAsync(WorkflowOperationRecord record, string code, CancellationToken cancellationToken)
        => FinishAsync(record, WorkflowOperationStatus.Failed, code, cancellationToken);

    private const string AttentionPhase = "Restore requires operator attention.";

    private Task FinishAsync(WorkflowOperationRecord record, WorkflowOperationStatus status, string? code, CancellationToken cancellationToken)
        => WriteFinishAsync(record with
        {
            Status = status,
            CurrentPhase = status == WorkflowOperationStatus.Succeeded ? "Restore and protection window completed." : AttentionPhase,
            ErrorMessage = code
        }, cancellationToken);

    private async Task WriteFinishAsync(WorkflowOperationRecord finished, CancellationToken cancellationToken)
    {
        var written = await store.TrySetAsync(finished with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        }, RestoreDeployAdmission.OwnerRetention, cancellationToken).ConfigureAwait(false);
        if (written)
            await ReleaseCellAsync(finished.OperationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReleaseCellAsync(string id, CancellationToken cancellationToken)
    {
        if (!await store.TryAcquireLeaseAsync(CellOwnerId, _owner, Lease, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            var owner = await store.GetAsync(CellOwnerId, cancellationToken).ConfigureAwait(false);
            var operation = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (owner is not null && string.Equals(owner.CurrentPhase, id, StringComparison.Ordinal) &&
                await RestoreDeployAdmission.CanReleaseOwnerAsync(store, operation, cancellationToken).ConfigureAwait(false) &&
                await store.TrySetAsync(owner with { CurrentPhase = null, UpdatedAt = DateTimeOffset.UtcNow }, RestoreDeployAdmission.OwnerRetention, cancellationToken).ConfigureAwait(false) &&
                operation?.Status == WorkflowOperationStatus.Failed)
                RestoreDeployAdmission.LogFailedOwnerReleased(logger, id);
        }
        finally
        {
            await store.ReleaseLeaseAsync(CellOwnerId, _owner, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RenewAsync(string id, CancellationTokenSource cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellation.Token).ConfigureAwait(false);
                if (!await store.RenewLeaseAsync(id, _owner, Lease, cancellation.Token).ConfigureAwait(false))
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Log.LeaseRenewalCancelled(logger, id);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LeaseFailed(logger, ex.GetType().Name);
            await cancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            _pacer.BeginPoll();
            var idle = false;
            try
            {
                var items = await store.ListActiveAsync(WorkflowOperationKind.PreMigrationRestore, stoppingToken).ConfigureAwait(false);
                idle = items.Count == 0;
                foreach (var item in items) await ReconcileAsync(item.OperationId, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.ScanFailed(logger, ex.GetType().Name);
            }
            // Idle scans back off from 5 s to 60 s (the pacer defaults). A local workflow-operation write wakes the
            // loop; a restore enqueued by another process starts within 60 s, and the backstop sweep runs every 2 min.
            await (idle ? _pacer.WaitIdleAsync(stoppingToken) : _pacer.WaitAfterWorkAsync(stoppingToken)).ConfigureAwait(false);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9580, LogLevel.Warning, "Restore reconciliation failed ({ExceptionType}).")]
        internal static partial void ReconcileFailed(ILogger logger, string exceptionType);

        [LoggerMessage(9581, LogLevel.Warning, "Restore scan failed ({ExceptionType}).")]
        internal static partial void ScanFailed(ILogger logger, string exceptionType);

        [LoggerMessage(9582, LogLevel.Warning, "Restore lease renewal failed ({ExceptionType}).")]
        internal static partial void LeaseFailed(ILogger logger, string exceptionType);

        [LoggerMessage(9584, LogLevel.Debug, "Restore reconciliation cancelled after lease loss for {OperationId}.")]
        internal static partial void ReconcileCancelled(ILogger logger, string operationId);

        [LoggerMessage(9585, LogLevel.Debug, "Restore lease renewal cancelled during cleanup for {OperationId}.")]
        internal static partial void RenewalCancelled(ILogger logger, string operationId);

        [LoggerMessage(9586, LogLevel.Debug, "Restore lease renewal stopped on cancellation for {OperationId}.")]
        internal static partial void LeaseRenewalCancelled(ILogger logger, string operationId);
    }

    internal sealed class CheckpointStarter(IWorkflowOperationStore store, DeployOperationExecutor deploy, DurableRestoreCompletionVerifier verifier, WorkflowOperationRecord record) : IPriorImageStarter
    {
        public async Task<bool> CheckpointRdsAsync(string phase, string instanceId, string? resourceId, int expectedSchema, CancellationToken cancellationToken)
        {
            var latest = await store.GetAsync(record.OperationId, cancellationToken).ConfigureAwait(false);
            if (latest?.PreMigrationRestore is null) return false;
            var checkpoint = latest with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = phase == "awaiting-rds" ? "Waiting for the restored database." : "Submitting the database restore.",
                PreMigrationRestore = latest.PreMigrationRestore with
                {
                    Phase = phase,
                    ExpectedSchema = expectedSchema,
                    RestoredInstanceId = instanceId,
                    RestoredResourceId = resourceId
                }
            };
            return await store.TrySetAsync(checkpoint, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public async Task<string?> StartAsync(OperationGatewayRequest request, string? executionPayload, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(executionPayload)) return null;
            var hostHash = await verifier.CaptureHostHashAsync(cancellationToken).ConfigureAwait(false);
            if (hostHash is null) return null;
            var workflowId = DeployWorkflowService.CreateOperationId(request.IdempotencyKey);
            var checkpoint = record with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Waiting for compatible prior image and its protection window.",
                PreMigrationRestore = record.PreMigrationRestore! with
                {
                    Phase = "awaiting-compatible-deploy",
                    DeployOperationId = workflowId,
                    RestoredHostHash = hostHash
                }
            };
            if (!await store.TrySetAsync(checkpoint, cancellationToken: cancellationToken).ConfigureAwait(false)) return null;
            var actual = await deploy.ExecuteRestoreAsync(request, executionPayload, record.OperationId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, workflowId, StringComparison.Ordinal)) throw new InvalidOperationException("Deploy operation did not match the saved checkpoint.");
            return workflowId;
        }

        public async Task<string?> StartRestoredAsync(OperationGatewayRequest request, string payload, int expectedSchema, string restoredHostHash, CancellationToken cancellationToken)
        {
            var workflowId = DeployWorkflowService.CreateOperationId(request.IdempotencyKey);
            var checkpoint = record with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Waiting for prior image and its protection window.",
                PreMigrationRestore = record.PreMigrationRestore! with
                {
                    Phase = "awaiting-deploy",
                    DeployOperationId = workflowId,
                    ExpectedSchema = expectedSchema,
                    RestoredHostHash = restoredHostHash
                }
            };
            if (!await store.TrySetAsync(checkpoint, cancellationToken: cancellationToken).ConfigureAwait(false)) return null;
            var actual = await deploy.ExecuteRestoreAsync(request, payload, record.OperationId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, workflowId, StringComparison.Ordinal)) throw new InvalidOperationException("Deploy operation did not match the saved checkpoint.");
            return workflowId;
        }
    }
}

internal sealed class DurableRestoreCompletionVerifier(
    IRestoredSchemaProbe schemaProbe,
    IRevisionSchemaCatalog revisions,
    IServingCustomerProbe customerProbe,
    IPreMigrationRestoreAudit audit,
    IConnectionSecretRetarget secrets,
    IOptions<RestoreCellOptions> options)
{
    public async Task<string?> VerifyAsync(WorkflowOperationRecord record, DeployExecutionPayload payload, int expectedSchema, CancellationToken cancellationToken)
    {
        var expectedHostHash = record.PreMigrationRestore?.RestoredHostHash;
        var host = await secrets.ReadHostAsync(options.Value.ConnectionSecretId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(host) || !HostMatches(host, expectedHostHash))
            return PreMigrationRestoreCodes.ReadbackIncomplete;
        var observed = await schemaProbe.ProbeAsync(host, cancellationToken).ConfigureAwait(false);
        var max = observed.Applied.Count == 0 ? (int?)null : observed.Applied.Max(item => item.Number);
        var priorMax = revisions.MaxSchema(payload.DesiredRevision) ?? -1;
        if (!observed.Known || !(max >= expectedSchema && max <= priorMax && observed.Applied.All(item => item.Number <= priorMax))
            || !await customerProbe.SucceededAsync(cancellationToken).ConfigureAwait(false))
            return PreMigrationRestoreCodes.ReadbackIncomplete;
        var confirmedHost = await secrets.ReadHostAsync(options.Value.ConnectionSecretId, cancellationToken).ConfigureAwait(false);
        if (confirmedHost is null || !HostMatches(confirmedHost, expectedHostHash))
            return PreMigrationRestoreCodes.ReadbackIncomplete;
        var written = await audit.AppendAsync(new PreMigrationRestoreAuditLine
        {
            Time = DateTimeOffset.UtcNow,
            Op = "rollback",
            RequestId = record.Audit.CorrelationId,
            Image = payload.DesiredRevision,
            BackupId = payload.BackupId,
            Ok = true,
            SchemaVersion = expectedSchema,
            ReadbackComplete = true,
            OperationId = record.OperationId
        }, cancellationToken).ConfigureAwait(false);
        return written ? null : PreMigrationRestoreCodes.AuditFailed;
    }

    public async Task<string?> VerifyCompatibleAsync(WorkflowOperationRecord record, DeployExecutionPayload payload, CancellationToken cancellationToken)
    {
        var expected = record.PreMigrationRestore?.RestoredHostHash;
        var host = await secrets.ReadHostAsync(options.Value.ConnectionSecretId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(host) || !HostMatches(host, expected)
            || !await customerProbe.SucceededAsync(cancellationToken).ConfigureAwait(false)) return PreMigrationRestoreCodes.ReadbackIncomplete;
        var confirmed = await secrets.ReadHostAsync(options.Value.ConnectionSecretId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(confirmed) || !HostMatches(confirmed, expected)) return PreMigrationRestoreCodes.ReadbackIncomplete;
        var written = await audit.AppendAsync(new PreMigrationRestoreAuditLine
        {
            Time = DateTimeOffset.UtcNow,
            Op = "rollback",
            RequestId = record.Audit.CorrelationId,
            Image = payload.DesiredRevision,
            BackupId = payload.BackupId,
            Ok = true,
            ReadbackComplete = true,
            OperationId = record.OperationId
        }, cancellationToken).ConfigureAwait(false);
        return written ? null : PreMigrationRestoreCodes.AuditFailed;
    }

    public async Task<string?> CaptureHostHashAsync(CancellationToken cancellationToken)
    {
        var host = await secrets.ReadHostAsync(options.Value.ConnectionSecretId, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(host) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host))).ToLowerInvariant();
    }

    private static bool HostMatches(string host, string? expected)
        => string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host))).ToLowerInvariant(), expected, StringComparison.Ordinal);
}
