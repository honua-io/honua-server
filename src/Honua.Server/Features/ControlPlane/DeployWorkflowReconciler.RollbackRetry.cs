// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    private static WorkflowOperationRecord PreserveActiveStatus(
        WorkflowOperationRecord operation,
        WorkflowOperationRecord updated)
    {
        if (operation.Status == WorkflowOperationStatus.Reconciling &&
            operation.Deploy!.Protection is { Phase: DeployProtectionPhase.Observing } &&
            updated.Status != WorkflowOperationStatus.Failed)
        {
            return updated with { Status = WorkflowOperationStatus.Reconciling, CompletedAt = null };
        }

        if (operation.Status == WorkflowOperationStatus.RollbackRequested)
        {
            var preserveRetryablePhase =
                updated.Status == WorkflowOperationStatus.RollbackRequested &&
                string.Equals(operation.CurrentPhase, DeployWorkflowService.RollbackSubmissionRetryablePhase, StringComparison.Ordinal);

            if (preserveRetryablePhase ||
                updated.Status is not (WorkflowOperationStatus.RollbackRequested
                    or WorkflowOperationStatus.RolledBack
                    or WorkflowOperationStatus.Failed
                    or WorkflowOperationStatus.ManualInterventionRequired))
            {
                return updated with
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    CompletedAt = null,
                    CurrentPhase = operation.CurrentPhase,
                    ErrorMessage = operation.ErrorMessage
                };
            }
        }

        return updated;
    }

    // Traffic is on a candidate that failed, so a throttled rollback call is retried on the next pass like any other
    // automatic rollback.
    private async Task RollBackFailedStepAsync(
        WorkflowOperationRecord operation, IDeployBackend backend, string reason, CancellationToken cancellationToken)
    {
        var recovering = await ApplyRollbackSignalsAsync(
            operation, operation, backend, false, false, true, reason, telemetrySignalEvaluator, cancellationToken).ConfigureAwait(false);
        await workflowStore.TrySetAsync(recovering, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // The observation limit measures how long a reachable provider takes to show the prior revision.
    private static DeployOperationSpec WithoutOutageInRollbackObservation(DeployOperationSpec spec)
        => ReadTransientFailureSince(spec) is { } outageStartedAt && ReadRollbackObservationStartedAt(spec) is { } observationStartedAt
            ? WithRollbackObservationStartedAt(spec, observationStartedAt + (DateTimeOffset.UtcNow - outageStartedAt))
            : spec;

    // An accepted rollback whose provider call failed transiently still has to reach the provider.
    private static bool AwaitsProviderEvidence(WorkflowOperationRecord current, WorkflowOperationRecord previous)
        => current.Status == WorkflowOperationStatus.RollbackRequested && !HasPendingRollbackRetry(previous);

    // An operator retry claims the record the same way, so only one of the two calls the provider.
    private async Task<WorkflowOperationRecord?> ClaimRollbackRetryAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        if (operation.Status != WorkflowOperationStatus.RollbackRequested)
        {
            return operation;
        }

        var claim = operation with { CurrentPhase = "Retrying the rollback with the deploy backend.", UpdatedAt = DateTimeOffset.UtcNow };
        return await workflowStore.TrySetAsync(claim, cancellationToken: cancellationToken).ConfigureAwait(false)
            ? claim with { Version = claim.Version + 1 }
            : null;
    }

    private async Task<DeployObservation> RequestProviderRollbackAsync(
        WorkflowOperationRecord operation,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        try
        {
            return await backend.RollbackAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            (operation.Status == WorkflowOperationStatus.RollbackRequested ||
                (ex is not DeployProviderTransientException && ReleaseReconciliationTransientErrors.IsTransient(ex))))
        {
            // The claim moved the stored version on, so a thrown error has to settle on the claimed record.
            Log.WorkflowOperationReconcileFailed(logger, operation.OperationId, ex);
            var isTransient = ReleaseReconciliationTransientErrors.IsTransient(ex);
            return new DeployObservation
            {
                Status = isTransient ? operation.Status : WorkflowOperationStatus.Failed,
                IsTransientFailure = isTransient,
                Message = $"Rollback provider submission was not confirmed ({ex.GetType().Name})."
            };
        }
    }
}
