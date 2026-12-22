// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowService
{
    // Nothing has changed at the provider in the first phase; in the second a provider change may have started.
    internal const string SubmittingPhase = "Submitting to deploy backend.";
    internal const string SubmissionPreparedPhase = "Prior revision recorded; submitting to deploy backend.";
    internal const string WithdrawnBeforeSubmissionPhase = "Rolled back before provider submission.";

    internal static WorkflowOperationRecord WithPreparedSubmission(WorkflowOperationRecord operation, DeploySubmissionResult prepared)
    {
        var now = DateTimeOffset.UtcNow;
        return prepared.Status == WorkflowOperationStatus.Failed
            ? operation with
            {
                Status = WorkflowOperationStatus.Failed,
                CurrentPhase = prepared.Message ?? "Backend submission failed.",
                ErrorMessage = prepared.Message,
                UpdatedAt = now,
                CompletedAt = now
            }
            : operation with
            {
                CurrentPhase = SubmissionPreparedPhase,
                UpdatedAt = now,
                Deploy = operation.Deploy! with { CurrentRevision = prepared.ObservedRevision ?? operation.Deploy.CurrentRevision }
            };
    }

    // Returns null when the stored operation is already the answer: the backend refused the deploy, another request
    // changed the operation, or a transient provider error left it for the reconciler to resume.
    private async Task<WorkflowOperationRecord?> PrepareSubmissionAsync(
        WorkflowOperationRecord operation, IDeployBackend backend, CancellationToken cancellationToken)
    {
        if (backend is not IResumableDeployBackend resumable || !resumable.CanResumeSubmission(operation))
        {
            return operation;
        }

        DeploySubmissionResult prepared;
        try
        {
            prepared = await resumable.PrepareSubmissionAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        catch (DeployProviderTransientException)
        {
            return null;
        }

        var claimed = await _workflowStore!.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
        if (claimed is not { Status: WorkflowOperationStatus.Submitted, CurrentPhase: SubmittingPhase })
        {
            return null;
        }

        var recorded = WithPreparedSubmission(claimed, prepared);
        var isRecorded = await _workflowStore.TrySetAsync(recorded, cancellationToken: cancellationToken).ConfigureAwait(false);
        return isRecorded && recorded.CurrentPhase == SubmissionPreparedPhase
            ? recorded with { Version = recorded.Version + 1 }
            : null;
    }

    // Keeps a rollback or another change that was claimed while the provider was called.
    private async Task<WorkflowOperationRecord?> SaveSubmissionAsync(
        WorkflowOperationRecord submitted, WorkflowOperationRecord outcome, CancellationToken cancellationToken)
    {
        if (!SubmitsUnderLease(outcome.Deploy!.TargetKind))
        {
            // The reconciler may already have observed the operation, and only this outcome has the prior revision.
            await _workflowStore!.SetAsync(outcome, cancellationToken: cancellationToken).ConfigureAwait(false);
            return outcome;
        }

        var stored = await _workflowStore!.GetAsync(outcome.OperationId, cancellationToken).ConfigureAwait(false);
        if (stored is null || stored.Status != submitted.Status || stored.CurrentPhase != submitted.CurrentPhase)
        {
            return stored;
        }

        return await _workflowStore.TrySetAsync(outcome with { Version = stored.Version }, cancellationToken: cancellationToken).ConfigureAwait(false)
            ? outcome
            : await _workflowStore.GetAsync(outcome.OperationId, cancellationToken).ConfigureAwait(false);
    }

    private static string? PriorRevision(WorkflowOperationRecord operation, DeploySubmissionResult submission)
        => operation.CurrentPhase == SubmissionPreparedPhase
            ? operation.Deploy!.CurrentRevision
            : submission.ObservedRevision ?? operation.Deploy!.CurrentRevision;

    private static bool SubmitsUnderLease(DeployTargetKind targetKind)
        => targetKind is DeployTargetKind.LocalCompose or DeployTargetKind.AwsEcs;

    private static bool RequiresSubmissionLease(WorkflowOperationRecord operation)
        => SubmitsUnderLease(operation.Deploy!.TargetKind) &&
            (operation.Deploy.TargetKind == DeployTargetKind.LocalCompose ||
             operation.Status is WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval);
}
