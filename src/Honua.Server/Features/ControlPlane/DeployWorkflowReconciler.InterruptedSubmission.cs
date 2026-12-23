// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    // A live submission holds the operation lease that this pass acquired, so an operation still in a
    // submission phase belongs to a caller that stopped before it recorded the provider's answer.
    private static IResumableDeployBackend? FindInterruptedSubmission(WorkflowOperationRecord operation, IDeployBackend backend)
        => operation is
        {
            Status: WorkflowOperationStatus.Submitted,
            CurrentPhase: DeployWorkflowService.SubmittingPhase or DeployWorkflowService.SubmissionPreparedPhase
        } && backend is IResumableDeployBackend resumable && resumable.CanResumeSubmission(operation)
            ? resumable
            : null;

    private static async Task<WorkflowOperationRecord> ResumeSubmissionAsync(
        WorkflowOperationRecord operation, IResumableDeployBackend backend, CancellationToken cancellationToken)
    {
        if (operation.CurrentPhase == DeployWorkflowService.SubmittingPhase)
        {
            var prepared = await backend.PrepareSubmissionAsync(operation, cancellationToken).ConfigureAwait(false);
            return DeployWorkflowService.WithPreparedSubmission(operation, prepared);
        }

        var submission = await backend.ResumeSubmissionAsync(operation, cancellationToken).ConfigureAwait(false);
        return operation with
        {
            Status = submission.Status,
            ProviderOperationId = submission.ProviderOperationId,
            CurrentPhase = submission.Message ?? "Submitted to deploy backend",
            ErrorMessage = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }
}
