// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    private async Task ReconcileCheckpointAsync(
        WorkflowOperationRecord operation, ICheckpointedDeployBackend backend, CancellationToken cancellationToken)
    {
        if (operation.CurrentPhase == ICheckpointedDeployBackend.PendingPhase)
        {
            // The marker is committed before migration starts. An interrupted migration is never
            // automatically repeated because its outcome may be unknown, so admission is decided first.
            await backend.EnsurePreparationAdmittedAsync(operation, cancellationToken).ConfigureAwait(false);
            var preparing = operation with
            {
                CurrentPhase = ICheckpointedDeployBackend.PreparingPhase,
                ErrorMessage = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            if (!await workflowStore.TrySetAsync(preparing, cancellationToken: cancellationToken).ConfigureAwait(false)) return;
            // The claim is not read back: an error on that read would leave a migration that never started looking interrupted.
            var claimed = preparing with { Version = preparing.Version + 1 };
            var checkpoint = await backend.PrepareCheckpointAsync(claimed, cancellationToken).ConfigureAwait(false);
            var prepared = claimed with
            {
                CurrentPhase = ICheckpointedDeployBackend.PreparedPhase,
                ProviderOperationId = checkpoint.CandidateRevision,
                ObservedState = checkpoint.OriginalServiceRevision,
                Deploy = claimed.Deploy! with { CurrentRevision = checkpoint.StableRevision },
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await SaveStepOutcomeAsync(prepared, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.RampPhase)
        {
            await ReconcileRampAsync(operation, (IDeployBackend)backend, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.CutoverPhase)
        {
            var cutover = await ((IDeployBackend)backend).PromoteAsync(operation, cancellationToken).ConfigureAwait(false);
            if (cutover.RollbackRecommended)
            {
                var failed = operation with
                {
                    ErrorMessage = cutover.Message ?? "Cutover failed; rollback requested.",
                    Deploy = operation.Deploy! with { TrafficExposedAt = operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow }
                };
                await RollBackFailedStepAsync(failed, (IDeployBackend)backend, cancellationToken).ConfigureAwait(false);
                return;
            }

            var exposed = operation with
            {
                Status = cutover.Status,
                CurrentPhase = cutover.Message ?? "Deploy traffic shift submitted.",
                ErrorMessage = cutover.Status == WorkflowOperationStatus.Failed ? cutover.Message : null,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = IsTerminal(cutover.Status) ? DateTimeOffset.UtcNow : null,
                Deploy = operation.Deploy! with
                {
                    TrafficExposedAt = cutover.Status == WorkflowOperationStatus.Reconciling
                        ? operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow : operation.Deploy.TrafficExposedAt
                }
            };
            await SaveStepOutcomeAsync(exposed, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.PreparedPhase)
        {
            var result = await backend.ActivateCheckpointAsync(operation, cancellationToken).ConfigureAwait(false);
            var activated = operation with
            {
                Status = result.Status,
                CurrentPhase = result.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling
                    ? ICheckpointedDeployBackend.ActivatedPhase : result.Message ?? operation.CurrentPhase,
                ErrorMessage = result.Status == WorkflowOperationStatus.Failed ? result.Message : null,
                Deploy = operation.Deploy! with
                {
                    TrafficExposedAt = result.Status == WorkflowOperationStatus.Reconciling
                        ? operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow
                        : operation.Deploy.TrafficExposedAt
                },
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = result.Status is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired
                    ? DateTimeOffset.UtcNow : null
            };
            await SaveStepOutcomeAsync(activated, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Unknown preparation outcomes cannot safely be replayed, including a process loss after
        // a migrate task started but before its result was durably recorded.
        var uncertain = operation with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            CurrentPhase = "Deploy preparation was interrupted; verify migration and provider state.",
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        };
        await workflowStore.TrySetAsync(uncertain, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
