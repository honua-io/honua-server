// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    private const string CanaryWeightParameterKey = "deployment.canary_weight_percentage";

    private static WorkflowOperationRecord? GetCanaryRampBakeHold(WorkflowOperationRecord current)
    {
        var deploy = current.Deploy;
        var ramp = deploy?.CanaryRamp;
        if (deploy == null || ramp == null || !ramp.IsValid)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var stepWeight = ramp.CurrentStepWeight ?? 100;

        if (ramp.CurrentStepStartedAt == null)
        {
            // A candidate that carries no traffic yet has nothing to bake.
            if (current.Status == WorkflowOperationStatus.Submitted && deploy.TrafficExposedAt is null)
            {
                return current;
            }

            // First observation of this step: start its bake clock and pin the step weight onto
            // the spec parameters so the backend serves the configured share on the next apply.
            var initialized = current with
            {
                UpdatedAt = now,
                CurrentPhase = $"Canary ramp baking step {ramp.CurrentStepIndex + 1} of {ramp.StepWeights.Count} at {stepWeight}% for {DescribeDuration(ramp.StepBakeDuration)} before the telemetry gate.",
                Deploy = deploy with
                {
                    Parameters = WithCanaryWeight(deploy.Parameters, stepWeight),
                    CanaryRamp = ramp with { CurrentStepStartedAt = now }
                }
            };

            return initialized;
        }

        var elapsed = now - ramp.CurrentStepStartedAt.Value;
        if (elapsed >= ramp.StepBakeDuration)
        {
            return null;
        }

        var remaining = ramp.StepBakeDuration - elapsed;
        return current with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = now,
            CompletedAt = null,
            CurrentPhase = $"Canary ramp baking step {ramp.CurrentStepIndex + 1} of {ramp.StepWeights.Count} at {stepWeight}% ({Math.Ceiling(Math.Max(remaining.TotalSeconds, 0)).ToString("0", CultureInfo.InvariantCulture)}s remaining before the telemetry gate).",
            ErrorMessage = null
        };
    }

    private static async Task<WorkflowOperationRecord> AdvanceOrPromoteCoreAsync(
        WorkflowOperationRecord current,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        var deploy = current.Deploy;
        var ramp = deploy?.CanaryRamp;

        if (deploy is { TrafficExposedAt: null } && backend is ICheckpointedDeployBackend checkpointed &&
            checkpointed.RequiresCheckpoint(current))
        {
            // Persist the gate decision before the routing write. The next leased reconciliation
            // performs the idempotent cutover, including after process loss.
            return current with
            {
                Status = WorkflowOperationStatus.Submitted,
                CurrentPhase = ICheckpointedDeployBackend.CutoverPhase,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        if (deploy != null && ramp != null && ramp.IsValid && !ramp.IsFinalStep)
        {
            var nextIndex = ramp.CurrentStepIndex + 1;
            var nextWeight = ramp.StepWeights[nextIndex];
            var rampedSpec = deploy with
            {
                Parameters = WithCanaryWeight(deploy.Parameters, nextWeight),
                CanaryRamp = ramp with
                {
                    CurrentStepIndex = nextIndex,
                    CurrentStepStartedAt = DateTimeOffset.UtcNow
                }
            };
            var rampedOperation = current with { Deploy = rampedSpec };
            // A step saved before its provider call can be repeated when the outcome of that call is unknown.
            if (backend is ICheckpointedDeployBackend)
            {
                return rampedOperation with
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    CurrentPhase = ICheckpointedDeployBackend.RampPhase,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Deploy = rampedSpec with { CanaryRamp = rampedSpec.CanaryRamp! with { CurrentStepStartedAt = null } }
                };
            }

            // Re-apply the deploy at the next step weight. StartAsync resolves the canary share
            // from the synchronized parameter, so backends shift traffic without a new contract.
            var stepObservation = await backend.StartAsync(rampedOperation, cancellationToken).ConfigureAwait(false);
            var stepStatus = stepObservation.Status == WorkflowOperationStatus.Failed
                ? WorkflowOperationStatus.Failed
                : WorkflowOperationStatus.Reconciling;

            return rampedOperation with
            {
                Status = stepStatus,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = IsTerminal(stepStatus) ? DateTimeOffset.UtcNow : null,
                ProviderOperationId = stepObservation.ProviderOperationId ?? current.ProviderOperationId,
                CurrentPhase = stepObservation.Message
                    ?? $"Canary ramp advanced to step {nextIndex + 1} of {ramp.StepWeights.Count} at {nextWeight}%.",
                ObservedState = stepObservation.ObservedRevision ?? current.ObservedState,
                ErrorMessage = stepStatus == WorkflowOperationStatus.Failed
                    ? stepObservation.Message ?? current.ErrorMessage
                    : null
            };
        }

        var promotionObservation = await backend.PromoteAsync(current, cancellationToken).ConfigureAwait(false);
        return current with
        {
            Status = promotionObservation.Status,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = IsTerminal(promotionObservation.Status) ? DateTimeOffset.UtcNow : null,
            ProviderOperationId = promotionObservation.ProviderOperationId ?? current.ProviderOperationId,
            CurrentPhase = promotionObservation.Message ?? current.CurrentPhase,
            ObservedState = promotionObservation.ObservedRevision ?? current.ObservedState,
            ErrorMessage = promotionObservation.Status == WorkflowOperationStatus.Failed
                ? promotionObservation.Message ?? current.ErrorMessage
                : current.ErrorMessage
        };
    }

    private static Dictionary<string, string> WithCanaryWeight(
        IReadOnlyDictionary<string, string> parameters,
        int weight)
        => new(parameters, StringComparer.Ordinal)
        {
            [CanaryWeightParameterKey] = weight.ToString(CultureInfo.InvariantCulture)
        };

    private static string DescribeDuration(TimeSpan duration)
        => duration.TotalMinutes >= 1
            ? $"{duration.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)}m"
            : $"{Math.Ceiling(duration.TotalSeconds).ToString("0", CultureInfo.InvariantCulture)}s";
}
