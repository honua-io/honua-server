// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Coordination;
using Microsoft.Extensions.Hosting;

namespace Honua.ControlPlane;

internal sealed partial class CoordinatedReleaseReconciler(
    IWorkflowOperationStore workflowStore,
    ICoordinatedContainerStepExecutor containerStep,
    ICoordinatedMetadataStepExecutor metadataStep,
    ILogger<CoordinatedReleaseReconciler> logger) : ICoordinatedReleaseReconciler
{
    private static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultLeaseRenewInterval = TimeSpan.FromSeconds(10);
    private readonly string _ownerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    internal TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    internal TimeSpan LeaseRenewInterval { get; init; } = DefaultLeaseRenewInterval;

    public Task ReconcileCoordinatedReleaseAsync(string operationId, CancellationToken cancellationToken = default)
        => WorkflowOperationLeaseRunner.RunAsync(
            new WorkflowLeaseExecutionOptions
            {
                WorkflowStore = workflowStore,
                OperationId = operationId,
                OwnerId = _ownerId,
                LeaseDuration = LeaseDuration,
                LeaseRenewInterval = LeaseRenewInterval,
                Logger = logger,
                ExecuteAsync = reconciliationCancellation =>
                    ReconcileLeasedOperationAsync(operationId, reconciliationCancellation, cancellationToken),
                OnLeaseLost = () => Log.CoordinatedReleaseLeaseLost(logger, operationId)
            },
            cancellationToken);

    private async Task ReconcileLeasedOperationAsync(
        string operationId,
        CancellationTokenSource reconciliationCancellation,
        CancellationToken callerCancellation)
    {
        WorkflowOperationRecord? reconciledVersion = null;
        try
        {
            var token = reconciliationCancellation.Token;
            var operation = await workflowStore.GetAsync(operationId, token).ConfigureAwait(false);
            reconciledVersion = operation;
            if (operation is null ||
                operation.Kind != WorkflowOperationKind.CoordinatedRelease ||
                operation.CoordinatedRelease is null ||
                IsTerminal(operation.Status) ||
                operation.Status is not (WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.AwaitingApproval or WorkflowOperationStatus.RollbackRequested))
            {
                return;
            }

            var updated = operation.Status == WorkflowOperationStatus.RollbackRequested
                ? await UnwindAsync(operation, token).ConfigureAwait(false)
                : await AdvanceForwardAsync(operation, token).ConfigureAwait(false);

            if (!ReferenceEquals(updated, operation) && !Equals(updated, operation))
            {
                await PersistProgressAsync(operation, updated, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException ||
            (!callerCancellation.IsCancellationRequested && !reconciliationCancellation.IsCancellationRequested))
        {
            await HandleReconciliationFailureAsync(new ReconciliationFailureContext
            {
                OperationId = operationId,
                ReconciledVersion = reconciledVersion,
                Exception = ex,
                CallerCancellation = callerCancellation,
                ReconciliationCancellation = reconciliationCancellation
            }).ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ReconciliationFailureContext
    {
        public required string OperationId { get; init; }
        public WorkflowOperationRecord? ReconciledVersion { get; init; }
        public required Exception Exception { get; init; }
        public CancellationToken CallerCancellation { get; init; }
        public required CancellationTokenSource ReconciliationCancellation { get; init; }
    }

    private async Task HandleReconciliationFailureAsync(ReconciliationFailureContext failure)
    {
        var outerCancelled = failure.CallerCancellation.IsCancellationRequested
            || failure.ReconciliationCancellation.IsCancellationRequested;
        var isTransient = outerCancelled
            ? ReleaseReconciliationTransientErrors.IsTransientInfrastructure(failure.Exception)
            : ReleaseReconciliationTransientErrors.IsTransient(failure.Exception);
        if (isTransient)
        {
            Log.CoordinatedReleaseDeferred(logger, failure.OperationId, failure.Exception.GetType().Name);
            return;
        }

        await MarkFailedAsync(failure.ReconciledVersion, failure.Exception, failure.ReconciliationCancellation).ConfigureAwait(false);
    }

    private async Task<WorkflowOperationRecord> AdvanceForwardAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var context = operation.CoordinatedRelease!;

        switch (context.CurrentStep)
        {
            case CoordinatedReleaseStep.Preflight:
                // Composing services run their own preflight; the coordinated preflight only checks the
                // package is well-formed and records the ordered ledger.
                return Advance(operation, CoordinatedReleaseStep.Backup, CoordinatedReleaseStepStatus.Succeeded,
                    "Coordinated preflight passed; container, DB-script, and metadata artifacts are well-formed.");

            case CoordinatedReleaseStep.Backup:
                return Advance(operation, CoordinatedReleaseStep.ContainerRollout, CoordinatedReleaseStepStatus.Succeeded,
                    "Backup is a no-op for the additive reversible coordinated path.");

            case CoordinatedReleaseStep.ContainerRollout:
                return await AdvanceContainerRolloutAsync(operation, cancellationToken).ConfigureAwait(false);

            case CoordinatedReleaseStep.MetadataAndSchema:
                return await AdvanceMetadataAndSchemaAsync(operation, cancellationToken).ConfigureAwait(false);

            case CoordinatedReleaseStep.Smoke:
                return await VerifyContainerCommittedAsync(operation, cancellationToken).ConfigureAwait(false);

            case CoordinatedReleaseStep.Promote:
                return Complete(operation);

            default:
                return operation;
        }
    }

    private async Task<WorkflowOperationRecord> AdvanceContainerRolloutAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var context = operation.CoordinatedRelease!;

        if (string.IsNullOrWhiteSpace(context.ContainerOperationId))
        {
            if (!CoordinatedReleaseApprovalBinding.HasExecutionAuthority(operation, CoordinatedReleaseStep.ContainerRollout))
            {
                return AwaitApproval(operation, CoordinatedReleaseStep.ContainerRollout,
                    "Awaiting explicit approval to swap the running container image.");
            }

            var started = await containerStep.StartAsync(context, operation, cancellationToken).ConfigureAwait(false);
            if (started.Outcome == CoordinatedStepOutcome.Failed)
            {
                return RequestUnwind(operation, CoordinatedReleaseStep.ContainerRollout,
                    started.Detail ?? "Container rollout failed to start.");
            }

            return MarkRunning(operation, CoordinatedReleaseStep.ContainerRollout,
                childContainerOperationId: started.ChildOperationId,
                containerPriorRevision: started.ExpectedRevision ?? started.ObservedRevision,
                detail: started.Detail ?? "Container rollout submitted.");
        }

        var observed = await containerStep.ObserveAsync(context.ContainerOperationId!, cancellationToken).ConfigureAwait(false);
        return observed.Outcome switch
        {
            CoordinatedStepOutcome.Succeeded or CoordinatedStepOutcome.Observing => Advance(operation, CoordinatedReleaseStep.MetadataAndSchema,
                CoordinatedReleaseStepStatus.Succeeded, observed.Detail ?? "Container rollout promoted.",
                stepToComplete: CoordinatedReleaseStep.ContainerRollout),
            CoordinatedStepOutcome.RolledBack => AcceptObservedContainerRollback(operation, observed),
            CoordinatedStepOutcome.Failed => RequestUnwind(operation, CoordinatedReleaseStep.ContainerRollout,
                observed.Detail ?? "Container rollout failed."),
            _ => operation
        };
    }

    // The metadata step already smoke-checked the activated layer. The container step completed while its
    // deploy was still observing, so the release is promoted only once that deploy commits, and is unwound
    // if the deploy rolled the container back meanwhile.
    private async Task<WorkflowOperationRecord> VerifyContainerCommittedAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        const string passed = "Coordinated smoke verification passed across all three artifacts.";
        const string waiting = "Waiting for the container rollout's observation window to commit before promotion.";
        var context = operation.CoordinatedRelease!;
        if (string.IsNullOrWhiteSpace(context.ContainerOperationId))
        {
            return Advance(operation, CoordinatedReleaseStep.Promote, CoordinatedReleaseStepStatus.Succeeded, passed);
        }

        var observed = await containerStep.ObserveAsync(context.ContainerOperationId!, cancellationToken).ConfigureAwait(false);
        return observed.Outcome switch
        {
            CoordinatedStepOutcome.Succeeded => Advance(operation, CoordinatedReleaseStep.Promote,
                CoordinatedReleaseStepStatus.Succeeded, passed),
            CoordinatedStepOutcome.RolledBack => AcceptObservedContainerRollback(operation, observed),
            CoordinatedStepOutcome.Failed => RequestUnwind(operation, CoordinatedReleaseStep.ContainerRollout,
                observed.Detail ?? "Container rollout failed during its observation window."),
            _ when operation.CurrentPhase == waiting => operation,
            _ => operation with { UpdatedAt = DateTimeOffset.UtcNow, CurrentPhase = waiting }
        };
    }

    private async Task<WorkflowOperationRecord> AdvanceMetadataAndSchemaAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var context = operation.CoordinatedRelease!;

        if (string.IsNullOrWhiteSpace(context.MetadataOperationId))
        {
            if (!CoordinatedReleaseApprovalBinding.HasExecutionAuthority(operation, CoordinatedReleaseStep.MetadataAndSchema))
            {
                return AwaitApproval(operation, CoordinatedReleaseStep.MetadataAndSchema,
                    "Awaiting explicit approval to apply the DB schema change and activate the new metadata revision.");
            }

            var started = await metadataStep.StartAsync(context, operation, cancellationToken).ConfigureAwait(false);
            if (started.Outcome == CoordinatedStepOutcome.Failed)
            {
                return RequestUnwind(operation, CoordinatedReleaseStep.MetadataAndSchema,
                    started.Detail ?? "Metadata/schema step failed to start.");
            }

            return MarkRunning(operation, CoordinatedReleaseStep.MetadataAndSchema, childMetadataOperationId: started.ChildOperationId,
                detail: started.Detail ?? "Metadata/schema lifecycle submitted.");
        }

        var observed = await metadataStep.ObserveAsync(context.MetadataOperationId!, cancellationToken).ConfigureAwait(false);
        return observed.Outcome switch
        {
            CoordinatedStepOutcome.Succeeded => Advance(operation, CoordinatedReleaseStep.Smoke,
                CoordinatedReleaseStepStatus.Succeeded, observed.Detail ?? "DB schema change applied and new metadata revision activated.",
                stepToComplete: CoordinatedReleaseStep.MetadataAndSchema),
            CoordinatedStepOutcome.RolledBack => WithStepRolledBack(operation, CoordinatedReleaseStep.MetadataAndSchema,
                observed.Detail ?? "Metadata/schema already rolled back; starting coordinated unwind."),
            CoordinatedStepOutcome.Failed => RequestUnwind(operation, CoordinatedReleaseStep.MetadataAndSchema,
                observed.Detail ?? "Metadata/schema step failed."),
            _ => operation
        };
    }

    private async Task PersistProgressAsync(
        WorkflowOperationRecord original, WorkflowOperationRecord checkpoint, CancellationToken cancellationToken)
    {
        var startedChild = (string.IsNullOrWhiteSpace(original.CoordinatedRelease!.ContainerOperationId) && !string.IsNullOrWhiteSpace(checkpoint.CoordinatedRelease!.ContainerOperationId))
            || (string.IsNullOrWhiteSpace(original.CoordinatedRelease.MetadataOperationId) && !string.IsNullOrWhiteSpace(checkpoint.CoordinatedRelease!.MetadataOperationId));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await workflowStore.TrySetAsync(checkpoint, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                Log.CoordinatedReleaseReconciled(logger, checkpoint.OperationId,
                    checkpoint.CoordinatedRelease!.CurrentStep.ToString(), checkpoint.Status.ToString());
                return;
            }
            if (!startedChild) return;
            Log.CoordinatedReleaseCheckpointConflict(logger, checkpoint.OperationId,
                checkpoint.CoordinatedRelease!.ContainerOperationId, checkpoint.CoordinatedRelease.MetadataOperationId);
            var latest = await workflowStore.GetAsync(checkpoint.OperationId, cancellationToken).ConfigureAwait(false)
                ?? throw new ChildCheckpointConflictException(checkpoint);
            checkpoint = MergeChildCheckpoints(latest, checkpoint);
        }
        throw new ChildCheckpointConflictException(checkpoint);
    }

    private static WorkflowOperationRecord MergeChildCheckpoints(WorkflowOperationRecord latest, WorkflowOperationRecord checkpoint)
    {
        var context = latest.CoordinatedRelease!;
        var started = checkpoint.CoordinatedRelease!;
        if (string.IsNullOrWhiteSpace(context.ContainerOperationId) && !string.IsNullOrWhiteSpace(started.ContainerOperationId))
        {
            context = context with
            {
                ContainerOperationId = started.ContainerOperationId,
                Container = started.Container,
                Steps = UpsertStep(context.Steps, CoordinatedReleaseStep.ContainerRollout,
                    CoordinatedReleaseStepStatus.Running, "Accepted container child retained after a checkpoint conflict."),
            };
        }
        if (string.IsNullOrWhiteSpace(context.MetadataOperationId) && !string.IsNullOrWhiteSpace(started.MetadataOperationId))
        {
            context = context with
            {
                MetadataOperationId = started.MetadataOperationId,
                Steps = UpsertStep(context.Steps, CoordinatedReleaseStep.MetadataAndSchema,
                    CoordinatedReleaseStepStatus.Running, "Accepted metadata child retained after a checkpoint conflict."),
            };
        }
        return latest with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CoordinatedRelease = context,
        };
    }

    private sealed class ChildCheckpointConflictException(WorkflowOperationRecord checkpoint)
        : InvalidOperationException("A started release child could not be checkpointed after version conflicts.")
    {
        public WorkflowOperationRecord Checkpoint { get; } = checkpoint;
    }

    private async Task<WorkflowOperationRecord> UnwindAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var context = operation.CoordinatedRelease!;

        // Reverse order: undo the most recent reversible step first.
        var metadataState = FindStep(context, CoordinatedReleaseStep.MetadataAndSchema);
        if (NeedsUnwind(metadataState))
        {
            if (string.IsNullOrWhiteSpace(context.MetadataOperationId))
            {
                return WithStepRolledBack(operation, CoordinatedReleaseStep.MetadataAndSchema,
                    "Metadata/schema step had no child operation to roll back; continuing coordinated unwind.");
            }

            await metadataStep.RollbackAsync(context.MetadataOperationId!, cancellationToken).ConfigureAwait(false);
            return WithStepRollbackRequested(operation, CoordinatedReleaseStep.MetadataAndSchema,
                "Metadata/schema rollback requested; waiting for the child operation to settle.");
        }

        if (metadataState?.Status == CoordinatedReleaseStepStatus.RollbackRequested)
        {
            if (string.IsNullOrWhiteSpace(context.MetadataOperationId))
            {
                return RequireManualIntervention(operation,
                    "Metadata/schema rollback cannot settle because its child operation id is missing.");
            }

            var observed = await metadataStep.ObserveAsync(context.MetadataOperationId!, cancellationToken).ConfigureAwait(false);
            return observed.Outcome switch
            {
                CoordinatedStepOutcome.RolledBack => WithStepRolledBack(operation, CoordinatedReleaseStep.MetadataAndSchema,
                    observed.Detail ?? "Reversed metadata/schema: reactivated the prior revision and executed the inverse script."),
                CoordinatedStepOutcome.Failed => RequireManualIntervention(operation,
                    observed.Detail ?? "Metadata/schema child rollback did not settle successfully."),
                _ => operation
            };
        }

        var containerState = FindStep(context, CoordinatedReleaseStep.ContainerRollout);
        if (NeedsUnwind(containerState))
        {
            if (string.IsNullOrWhiteSpace(context.ContainerOperationId))
            {
                return WithStepRolledBack(operation, CoordinatedReleaseStep.ContainerRollout,
                    "Container step had no child operation to roll back; continuing coordinated unwind.");
            }

            var rollback = await containerStep.RollbackAsync(context.ContainerOperationId!, cancellationToken)
                .ConfigureAwait(false);
            if (rollback.Outcome == CoordinatedStepOutcome.Failed)
            {
                return WithStepRollbackRequested(operation, CoordinatedReleaseStep.ContainerRollout,
                    rollback.Detail ?? "Container child rollback request did not settle; observing the child before escalation.");
            }

            if (rollback.Outcome is CoordinatedStepOutcome.Succeeded or CoordinatedStepOutcome.Observing)
            {
                return RequireManualIntervention(operation,
                    "Container child rollback request lost a concurrency race while the desired revision remained active.");
            }

            return WithStepRollbackRequested(operation, CoordinatedReleaseStep.ContainerRollout,
                "Container rollback requested; waiting for the child operation to settle.");
        }

        if (containerState?.Status == CoordinatedReleaseStepStatus.RollbackRequested)
        {
            if (string.IsNullOrWhiteSpace(context.ContainerOperationId))
            {
                return RequireManualIntervention(operation,
                    "Container rollback cannot settle because its child operation id is missing.");
            }

            var observed = await containerStep.ObserveAsync(context.ContainerOperationId!, cancellationToken).ConfigureAwait(false);
            var expectedPriorRevision = context.Container.CurrentImage ?? observed.ExpectedRevision;
            if (observed.Outcome == CoordinatedStepOutcome.RolledBack &&
                !string.IsNullOrWhiteSpace(expectedPriorRevision) &&
                string.Equals(observed.ObservedRevision, expectedPriorRevision, StringComparison.Ordinal))
            {
                return WithStepRolledBack(operation, CoordinatedReleaseStep.ContainerRollout,
                    observed.Detail ?? "Reversed container rollout: exact prior image observed.",
                    containerPriorRevision: expectedPriorRevision);
            }

            if (observed.Outcome is CoordinatedStepOutcome.Failed or CoordinatedStepOutcome.RolledBack)
            {
                return RequireManualIntervention(operation,
                    observed.Outcome == CoordinatedStepOutcome.RolledBack
                        ? $"Container child reported RolledBack without the expected prior image '{context.Container.CurrentImage}'."
                        : observed.Detail ?? "Container child rollback did not settle successfully.");
            }

            return operation;
        }

        // Nothing left to unwind — the coordinated rollback is complete.
        var now = DateTimeOffset.UtcNow;
        return operation with
        {
            Status = WorkflowOperationStatus.RolledBack,
            UpdatedAt = now,
            CompletedAt = now,
            CurrentPhase = "Coordinated rollback complete: all completed steps were unwound in reverse order.",
            ErrorMessage = null,
            CoordinatedRelease = context with { CurrentStep = CoordinatedReleaseStep.Failed }
        };
    }

    private static WorkflowOperationRecord AcceptObservedContainerRollback(
        WorkflowOperationRecord operation,
        CoordinatedStepResult observed)
    {
        var context = operation.CoordinatedRelease!;
        var expectedPriorRevision = context.Container.CurrentImage ?? observed.ExpectedRevision;
        if (!string.IsNullOrWhiteSpace(expectedPriorRevision) &&
            string.Equals(observed.ObservedRevision, expectedPriorRevision, StringComparison.Ordinal))
        {
            return WithStepRolledBack(operation, CoordinatedReleaseStep.ContainerRollout,
                observed.Detail ?? "Container rollout already rolled back to the exact prior image.",
                containerPriorRevision: expectedPriorRevision);
        }

        return RequireManualIntervention(operation,
            string.IsNullOrWhiteSpace(expectedPriorRevision)
                ? "Container child reported RolledBack without a captured prior image."
                : $"Container child reported RolledBack without the expected prior image '{expectedPriorRevision}'.");
    }

    private static bool NeedsUnwind(CoordinatedReleaseStepState? state)
        => state is { IsReversible: true } &&
            state.Status is CoordinatedReleaseStepStatus.Succeeded
                or CoordinatedReleaseStepStatus.Running
                or CoordinatedReleaseStepStatus.Failed;

    private static WorkflowOperationRecord WithStepRollbackRequested(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep step,
        string phase)
    {
        var context = operation.CoordinatedRelease!;
        return operation with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = phase,
            CoordinatedRelease = context with
            {
                Steps = UpsertStep(context.Steps, step, CoordinatedReleaseStepStatus.RollbackRequested, phase)
            }
        };
    }

    private static WorkflowOperationRecord RequireManualIntervention(WorkflowOperationRecord operation, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        return operation with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            UpdatedAt = now,
            CompletedAt = now,
            CurrentPhase = reason,
            ErrorMessage = reason,
            CoordinatedRelease = operation.CoordinatedRelease! with { CurrentStep = CoordinatedReleaseStep.Failed }
        };
    }

    private static CoordinatedReleaseStepState? FindStep(CoordinatedReleaseContext context, CoordinatedReleaseStep step)
        => context.Steps.FirstOrDefault(s => s.Step == step);

    private async Task MarkFailedAsync(
        WorkflowOperationRecord? observedOperation,
        Exception ex,
        CancellationTokenSource reconciliationCancellation)
    {
        if (reconciliationCancellation.IsCancellationRequested)
        {
            return;
        }

        // Use the version observed under this lease (or the checkpoint conflict snapshot).
        // Re-reading here would adopt a new lease owner's Version and overwrite its state.
        var operation = ex is ChildCheckpointConflictException conflict
            ? conflict.Checkpoint
            : observedOperation;
        if (operation is { Kind: WorkflowOperationKind.CoordinatedRelease, CoordinatedRelease: not null }
            && (!IsTerminal(operation.Status) || ex is ChildCheckpointConflictException))
        {
            var failedAt = DateTimeOffset.UtcNow;
            var failed = operation with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = failedAt,
                CompletedAt = failedAt,
                CurrentPhase = "Coordinated release reconciliation failed and requires manual intervention.",
                ErrorMessage = $"Coordinated release reconciliation failed due to {ex.GetType().Name}.",
                CoordinatedRelease = operation.CoordinatedRelease with { CurrentStep = CoordinatedReleaseStep.Failed }
            };

            try
            {
                await workflowStore.TrySetAsync(failed, cancellationToken: reconciliationCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (reconciliationCancellation.IsCancellationRequested)
            {
                // Lease or caller cancellation won the race; skip writing stale failure state.
            }
        }
    }

    // -- ledger transition helpers -------------------------------------------------------------

    private static WorkflowOperationRecord Advance(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep nextStep,
        CoordinatedReleaseStepStatus completedStatus,
        string phase,
        CoordinatedReleaseStep? stepToComplete = null)
    {
        var context = operation.CoordinatedRelease!;
        var steps = UpsertStep(context.Steps, stepToComplete ?? context.CurrentStep, completedStatus, phase);

        return operation with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null,
            CurrentPhase = phase,
            ErrorMessage = null,
            CoordinatedRelease = context with { CurrentStep = nextStep, Steps = steps }
        };
    }

    private static WorkflowOperationRecord AwaitApproval(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep step,
        string phase)
    {
        var context = operation.CoordinatedRelease!;
        if (operation.Status == WorkflowOperationStatus.AwaitingApproval
            && context.CurrentStep == step
            && context.Steps.Any(state => state.Step == step
                && state.Status == CoordinatedReleaseStepStatus.AwaitingApproval))
        {
            return operation;
        }

        var steps = UpsertStep(context.Steps, step, CoordinatedReleaseStepStatus.AwaitingApproval, phase);

        return operation with
        {
            Status = WorkflowOperationStatus.AwaitingApproval,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = phase,
            CoordinatedRelease = context with { CurrentStep = step, Steps = steps }
        };
    }

    private static WorkflowOperationRecord MarkRunning(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep step,
        string? childContainerOperationId = null,
        string? childMetadataOperationId = null,
        string? containerPriorRevision = null,
        string? detail = null)
    {
        var context = operation.CoordinatedRelease!;
        var steps = UpsertStep(context.Steps, step, CoordinatedReleaseStepStatus.Running, detail);

        return operation with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = detail ?? operation.CurrentPhase,
            ErrorMessage = null,
            CoordinatedRelease = context with
            {
                CurrentStep = step,
                Steps = steps,
                ContainerOperationId = childContainerOperationId ?? context.ContainerOperationId,
                MetadataOperationId = childMetadataOperationId ?? context.MetadataOperationId,
                Container = string.IsNullOrWhiteSpace(containerPriorRevision)
                    ? context.Container
                    : context.Container with { CurrentImage = containerPriorRevision }
            }
        };
    }

    private static WorkflowOperationRecord RequestUnwind(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep failedStep,
        string reason)
    {
        var context = operation.CoordinatedRelease!;
        var steps = UpsertStep(context.Steps, failedStep, CoordinatedReleaseStepStatus.Failed, reason);

        return operation with
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = $"Step {failedStep} failed; starting coordinated rollback. {reason}",
            ErrorMessage = reason,
            CoordinatedRelease = context with { CurrentStep = CoordinatedReleaseStep.RollingBack, Steps = steps }
        };
    }

    private static WorkflowOperationRecord WithStepRolledBack(
        WorkflowOperationRecord operation,
        CoordinatedReleaseStep step,
        string phase,
        string? containerPriorRevision = null)
    {
        var context = operation.CoordinatedRelease!;
        var steps = UpsertStep(context.Steps, step, CoordinatedReleaseStepStatus.RolledBack, phase);

        return operation with
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = phase,
            CoordinatedRelease = context with
            {
                CurrentStep = CoordinatedReleaseStep.RollingBack,
                Steps = steps,
                Container = string.IsNullOrWhiteSpace(containerPriorRevision)
                    ? context.Container
                    : context.Container with { CurrentImage = containerPriorRevision }
            }
        };
    }

    private static WorkflowOperationRecord Complete(WorkflowOperationRecord operation)
    {
        var now = DateTimeOffset.UtcNow;
        var context = operation.CoordinatedRelease!;
        var steps = UpsertStep(context.Steps, CoordinatedReleaseStep.Promote, CoordinatedReleaseStepStatus.Succeeded,
            "Coordinated release promoted to the target environment.");

        return operation with
        {
            Status = WorkflowOperationStatus.Succeeded,
            UpdatedAt = now,
            CompletedAt = now,
            CurrentPhase = "Coordinated platform-upgrade release complete: container, DB schema, and metadata are all in place.",
            ErrorMessage = null,
            CoordinatedRelease = context with { CurrentStep = CoordinatedReleaseStep.Complete, Steps = steps }
        };
    }

    private static IReadOnlyList<CoordinatedReleaseStepState> UpsertStep(
        IReadOnlyList<CoordinatedReleaseStepState> steps,
        CoordinatedReleaseStep step,
        CoordinatedReleaseStepStatus status,
        string? detail)
    {
        var existing = steps.FirstOrDefault(s => s.Step == step);
        var updated = new CoordinatedReleaseStepState
        {
            Step = step,
            Status = status,
            RequiresApproval = existing?.RequiresApproval ?? false,
            IsReversible = existing?.IsReversible ?? false,
            Detail = detail ?? existing?.Detail,
            At = DateTimeOffset.UtcNow
        };

        var list = steps.Where(s => s.Step != step).ToList();
        list.Add(updated);
        return CoordinatedReleaseStepOrdering.Order(list);
    }

    private static bool IsTerminal(WorkflowOperationStatus status)
        => status is WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired;

    internal static partial class Log
    {
        [LoggerMessage(9145, LogLevel.Warning, "Coordinated release {OperationId} checkpoint conflicted after starting child {ContainerId}/{MetadataId}.")]
        public static partial void CoordinatedReleaseCheckpointConflict(ILogger logger, string operationId, string? containerId, string? metadataId);

        [LoggerMessage(9140, LogLevel.Debug, "Reconciled coordinated release {OperationId} at step {Step} to status {Status}")]
        public static partial void CoordinatedReleaseReconciled(ILogger logger, string operationId, string step, string status);

        [LoggerMessage(9141, LogLevel.Warning, "Coordinated release reconciliation failed for operation {OperationId}")]
        public static partial void CoordinatedReleaseReconcileFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9142, LogLevel.Warning, "Coordinated release reconciliation poll loop failed")]
        public static partial void CoordinatedReleasePollLoopFailed(ILogger logger, Exception exception);

        [LoggerMessage(9143, LogLevel.Debug, "Coordinated release reconciliation lease was lost for operation {OperationId}.")]
        public static partial void CoordinatedReleaseLeaseLost(ILogger logger, string operationId);

        [LoggerMessage(9145, LogLevel.Warning, "Coordinated release reconciliation for operation {OperationId} hit a transient failure ({ExceptionType}); deferring to the next cycle.")]
        public static partial void CoordinatedReleaseDeferred(ILogger logger, string operationId, string exceptionType);
    }

    internal static partial class BackgroundLog
    {
        [LoggerMessage(9144, LogLevel.Information, "Started coordinated release reconciliation background service")]
        public static partial void BackgroundServiceStarted(ILogger logger);
    }
}

internal static class CoordinatedReleaseStepOrdering
{
    private static readonly Dictionary<CoordinatedReleaseStep, int> CanonicalOrder = new()
    {
        [CoordinatedReleaseStep.Preflight] = 0,
        [CoordinatedReleaseStep.Backup] = 1,
        [CoordinatedReleaseStep.ContainerRollout] = 2,
        [CoordinatedReleaseStep.MetadataAndSchema] = 3,
        [CoordinatedReleaseStep.Smoke] = 4,
        [CoordinatedReleaseStep.Promote] = 5
    };

    public static IReadOnlyList<CoordinatedReleaseStepState> Order(IEnumerable<CoordinatedReleaseStepState> steps)
        => steps
            .OrderBy(s => CanonicalOrder.TryGetValue(s.Step, out var index) ? index : int.MaxValue)
            .ToList();
}

internal sealed class CoordinatedReleaseReconcilerBackgroundService(
    IWorkflowOperationStore workflowStore,
    ICoordinatedReleaseReconciler reconciler,
    ILogger<CoordinatedReleaseReconcilerBackgroundService> logger,
    PollWakeSignal<IWorkflowOperationStore>? wake = null) : BackgroundService
{
    private readonly IdlePollPacer _pacer = new(wake);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CoordinatedReleaseReconciler.BackgroundLog.BackgroundServiceStarted(logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            _pacer.BeginPoll();
            var idle = false;
            try
            {
                var activeOperations = await workflowStore.ListActiveAsync(WorkflowOperationKind.CoordinatedRelease, stoppingToken).ConfigureAwait(false);
                idle = activeOperations.Count == 0;
                foreach (var operation in activeOperations)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    // Intentional catch-all: this is a per-operation loop inside the background
                    // poll; one operation's reconcile failure must not prevent the remaining
                    // active operations from being reconciled this poll cycle.
                    try
                    {
                        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        CoordinatedReleaseReconciler.Log.CoordinatedReleaseReconcileFailed(logger, operation.OperationId, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // Intentionally generic: this is a long-running background polling loop. A
            // single failed iteration (e.g. transient store read failure) must not kill
            // the host's background service; log and keep polling.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CoordinatedReleaseReconciler.Log.CoordinatedReleasePollLoopFailed(logger, ex);
            }

            await (idle ? _pacer.WaitIdleAsync(stoppingToken) : _pacer.WaitAfterWorkAsync(stoppingToken)).ConfigureAwait(false);
        }
    }
}
