// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowService
{
    // A saved canary step that has not reached the provider is found by its phase, so a refused promotion keeps it.
    private static WorkflowOperationRecord WithRefusedPromotion(
        WorkflowOperationRecord operation, string? phaseBeforePromotion, Exception refusal)
        => operation with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = phaseBeforePromotion == ICheckpointedDeployBackend.RampPhase
                ? phaseBeforePromotion
                : refusal is DeployAdmissionBlockedException
                    ? "Manual promotion blocked by deployment admission policy."
                    : "Manual promotion hit a transient provider error; promote again.",
            ErrorMessage = refusal.Message,
            Deploy = operation.Deploy! with { ManualPromotionPending = false }
        };

    private static async Task<string?> DescribeCutoverBlockerAsync(
        WorkflowOperationRecord operation, IDeployBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            var readiness = await backend.ObserveAsync(operation, cancellationToken).ConfigureAwait(false);
            return readiness is { Status: WorkflowOperationStatus.Submitted, PromotionRecommended: true }
                ? null
                : "The checkpointed candidate must be healthy before manual cutover.";
        }
        catch (DeployProviderTransientException)
        {
            return "The checkpointed candidate's health could not be read; retry the promotion.";
        }
    }
}
