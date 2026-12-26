// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using Amazon;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.ElasticLoadBalancingV2;
using Amazon.ElasticLoadBalancingV2.Model;
using Amazon.Runtime;
using Honua.Cloud.Aws.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ServiceDefaults;
using AlbAction = Amazon.ElasticLoadBalancingV2.Model.Action;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    public async Task<DeployObservation> ObserveAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var spec = operation.Deploy ?? throw new InvalidOperationException("Deploy workflow operation is missing deploy metadata.");
        cancellationToken.ThrowIfCancellationRequested();

        var target = ResolveTarget(spec);

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendObserve, operation, target);

        try
        {
            var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
                IsSingleServiceRollingMode(spec, target);
            EnsureValidTarget(target, requireAlbRouting: !singleServiceImageRollout);
            var observation = singleServiceImageRollout
                ? await ObserveSingleServiceImageAsync(operation, spec, target, cancellationToken).ConfigureAwait(false)
                : await ObserveCanaryRolloutAsync(operation, target, cancellationToken).ConfigureAwait(false);
            return ForgetTargetReplacementUnlessWaiting(spec, observation);
        }
        catch (Exception ex) when (IsAwsRuntimeException(ex))
        {
            Log.StateLookupFailed(logger, operation.OperationId, spec.TargetId, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error);
            return ObserveFailedLookup(operation, ex);
        }
    }

    private static DeployObservation ObserveFailedLookup(WorkflowOperationRecord operation, Exception failure)
    {
        if (IsTransientAwsException(failure))
        {
            throw new DeployProviderTransientException("ECS/ALB state lookup hit a transient AWS error.", failure);
        }

        return SanitizedFailure(operation, failure);
    }

    private async Task<DeployObservation> ObserveCanaryRolloutAsync(
        WorkflowOperationRecord operation,
        AwsEcsAlbDeployTarget target,
        CancellationToken cancellationToken)
    {
        var spec = operation.Deploy!;
        _ = TryResolveCanaryWeightPercentage(spec.Parameters, out var desiredCanaryWeight, out _);
        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && spec.CanaryRamp is { IsValid: true } ramp)
        {
            desiredCanaryWeight = ramp.CurrentStepWeight;
        }

        var ruleState = await AlbClient.GetListenerRuleWeightsAsync(
                target.ListenerRuleArn!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);
        var serviceState = await EcsClient.DescribeServiceAsync(
                target.Cluster!,
                target.CanaryService!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);

        var albWeights = SummarizeAlbWeights(ruleState, target);
        Log.StateObserved(logger, target.CanaryService!, serviceState.RunningCount, serviceState.DesiredCount, albWeights.CanaryShare);

        if (operation.Status == WorkflowOperationStatus.RollbackRequested)
        {
            // Weights and a settled canary are routing convergence only. A warm canary
            // (pending == 0, tasks still running) is expected and is not the restored
            // revision. Terminal RolledBack requires the stable service's task definition,
            // stable target health, and a functional query — see CompleteEcsRollbackAsync.
            if (albWeights.MatchesExpectedShare(0) && IsCanaryDeploymentSettled(serviceState))
            {
                return await CompleteEcsRollbackAsync(operation, spec, target, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!albWeights.MatchesExpectedShare(0))
            {
                await ReturnTrafficToStableAsync(operation, cancellationToken).ConfigureAwait(false);
            }

            return new DeployObservation
            {
                Status = WorkflowOperationStatus.RollbackRequested,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = serviceState.TaskDefinitionArn,
                Message = $"ECS/ALB rollout rollback is still settling canary service '{target.CanaryService}' (pending={serviceState.PendingCount}, canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare})."
            };
        }

        // Promotion or success requires the ECS PRIMARY deployment to actually be
        // running the requested task definition with no old ACTIVE deployment
        // still serving traffic. Aggregate service counts can satisfy
        // RunningCount >= DesiredCount while ECS is still draining a previous
        // deployment, so deployment-level state is the source of truth here.
        // A digest is not itself a task definition. Convergence compares the
        // registered ARN recorded when the rollout started.
        var desiredTaskDefinition = spec.DesiredRevision;
        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision))
        {
            if (!ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = "ECS image convergence is waiting for the registered task definition."
                };
            }

            desiredTaskDefinition = operation.ProviderOperationId!;
        }

        if (HasFailedRollout(serviceState, desiredTaskDefinition))
        {
            return FailedRolloutObservation(operation, serviceState);
        }

        var convergence = EvaluateDeploymentConvergence(serviceState, desiredTaskDefinition);
        var primaryRevision = convergence.PrimaryTaskDefinitionArn ?? serviceState.TaskDefinitionArn;

        // ALB target-group weights are relative; the deploy controller writes
        // pairs that always sum to 100 with no other target groups. A rule that
        // does not normalize to that contract (e.g. canary=100/stable=100, a
        // third target group with non-zero weight, or partial weight drift)
        // cannot be treated as a stable rollout endpoint regardless of the
        // canary share, so PromotionRecommended and Succeeded both require
        // MatchesExpectedShare on the configured share.
        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && !convergence.IsConverged &&
            operation.Deploy?.TrafficExposedAt is null)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = "ECS candidate is converging before traffic shift."
            };
        }

        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && convergence.IsConverged &&
            operation.Deploy?.TrafficExposedAt is null)
        {
            var health = await AlbClient.DescribeTargetHealthAsync(target.CanaryTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
            if (serviceState.DesiredCount <= 0 || health.HealthyCount < serviceState.DesiredCount)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Submitted,
                    ProviderOperationId = operation.ProviderOperationId,
                    Message = "ECS candidate is waiting for healthy load balancer targets."
                };
            }

            if (albWeights.MatchesExpectedShare(0))
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Submitted,
                    ProviderOperationId = operation.ProviderOperationId,
                    PromotionRecommended = true,
                    Message = "ECS candidate is ready for the pre-cutover checks."
                };
            }

            return new DeployObservation
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                ProviderOperationId = operation.ProviderOperationId,
                Message = "ECS traffic routing changed before cutover."
            };
        }

        // A task definition deploy routes traffic when it is submitted, before its exposure is recorded.
        if ((!ReleaseImageDigest.IsImmutable(spec.DesiredRevision) || spec.TrafficExposedAt is not null) &&
            convergence.IsConverged && !albWeights.MatchesExpectedShare(0))
        {
            var health = await AlbClient.DescribeTargetHealthAsync(target.CanaryTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
            if (serviceState.DesiredCount <= 0 || health.HealthyCount < serviceState.DesiredCount)
            {
                var rollback = new DeployObservation
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    ProviderOperationId = operation.ProviderOperationId,
                    RollbackRecommended = true,
                    Message = "ECS candidate load balancer targets are unhealthy; rollback is required."
                };
                return health.IsReplacingTargets
                    ? ObserveTargetReplacement(operation, primaryRevision, rollback)
                    : rollback;
            }
        }

        if (albWeights.MatchesExpectedShare(100) && convergence.IsConverged)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Succeeded,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = $"ECS canary service '{target.CanaryService}' is serving 100% of traffic on task definition '{desiredTaskDefinition}'."
            };
        }

        if (desiredCanaryWeight.HasValue &&
            albWeights.MatchesExpectedShare(desiredCanaryWeight.Value) &&
            convergence.IsConverged)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                PromotionRecommended = true,
                Message = $"ECS canary service '{target.CanaryService}' is holding {albWeights.CanaryShare}% of traffic on task definition '{desiredTaskDefinition}' and is ready for promotion."
            };
        }

        var context = new ZeroTrafficObservationContext
        {
            Operation = operation,
            Target = target,
            DesiredCanaryWeight = desiredCanaryWeight,
            DesiredTaskDefinition = desiredTaskDefinition,
            PrimaryRevision = primaryRevision,
            DesiredCount = serviceState.DesiredCount,
            Reason = convergence.Reason
        };
        if (!convergence.IsConverged)
        {
            return await ObserveUnsettledCanaryAsync(context, albWeights, cancellationToken).ConfigureAwait(false);
        }

        if (AwaitsFirstTraffic(operation, albWeights))
        {
            return await ObserveZeroTrafficTaskDefinitionAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var converging = new DeployObservation
        {
            Status = WorkflowOperationStatus.Reconciling,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = primaryRevision,
            Message = $"ECS canary service '{target.CanaryService}' is converging on ALB weights (canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare}, sum={albWeights.Sum}{(albWeights.HasUnexpectedTargets ? ", unexpected target groups" : string.Empty)})."
        };
        return albWeights.MatchesExpectedShare(0) ? ObserveBoundedWait(operation, converging) : converging;
    }

    private async Task<DeployObservation> ObserveSingleServiceImageAsync(
        WorkflowOperationRecord operation,
        DeployOperationSpec spec,
        AwsEcsAlbDeployTarget target,
        CancellationToken cancellationToken)
    {
        var serviceState = await EcsClient.DescribeServiceAsync(
                target.Cluster!,
                target.CanaryService!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);

        if (operation.Status == WorkflowOperationStatus.RollbackRequested)
        {
            if (string.IsNullOrWhiteSpace(spec.CurrentRevision))
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.ManualInterventionRequired,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = "Rollback requires a previously observed task definition, but none was captured for this operation."
                };
            }

            if (!string.Equals(serviceState.TaskDefinitionArn, spec.CurrentRevision, StringComparison.Ordinal))
            {
                await RestoreStableServiceWhenReadyAsync(operation, spec, target, cancellationToken)
                    .ConfigureAwait(false);
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = $"ECS single-service rollback is reverting '{target.CanaryService}' to '{spec.CurrentRevision}'."
                };
            }

            var rollbackConvergence = EvaluateDeploymentConvergence(serviceState, spec.CurrentRevision);
            if (!rollbackConvergence.IsConverged)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = $"ECS single-service rollback is still settling '{target.CanaryService}': {rollbackConvergence.Reason}."
                };
            }

            return await CompleteSingleServiceRollbackAsync(operation, spec, target, serviceState, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = serviceState.TaskDefinitionArn,
                Message = "ECS image convergence is waiting for the registered task definition."
            };
        }

        var desiredTaskDefinition = operation.ProviderOperationId!;
        if (HasFailedRollout(serviceState, desiredTaskDefinition))
        {
            return FailedRolloutObservation(operation, serviceState);
        }

        var convergence = EvaluateDeploymentConvergence(serviceState, desiredTaskDefinition);
        var primaryRevision = convergence.PrimaryTaskDefinitionArn ?? serviceState.TaskDefinitionArn;
        if (!convergence.IsConverged)
        {
            return await ObserveUnsettledTargetsAsync(operation, new DeployObservation
            {
                Status = operation.Deploy?.TrafficExposedAt is null
                    ? WorkflowOperationStatus.Submitted
                    : WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = $"ECS service '{target.CanaryService}' is rolling to '{desiredTaskDefinition}': {convergence.Reason}."
            }, cancellationToken).ConfigureAwait(false);
        }

        var healthy = serviceState.DesiredCount > 0 && serviceState.RunningCount >= serviceState.DesiredCount;
        var replacingTargets = false;
        var healthTargetGroupArn = target.CanaryTargetGroupArn ?? target.StableTargetGroupArn;
        if (healthy && !string.IsNullOrWhiteSpace(healthTargetGroupArn))
        {
            var health = await AlbClient.DescribeTargetHealthAsync(healthTargetGroupArn, target.Region, cancellationToken)
                .ConfigureAwait(false);
            healthy = health.HealthyCount >= serviceState.DesiredCount;
            replacingTargets = health.IsReplacingTargets;
        }

        if (!healthy && operation.Deploy?.TrafficExposedAt is null)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = "ECS candidate is waiting for healthy service targets."
            };
        }

        if (!healthy)
        {
            var rollback = new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                RollbackRecommended = true,
                Message = "ECS service targets are unhealthy; rollback is required."
            };
            return replacingTargets ? ObserveTargetReplacement(operation, primaryRevision, rollback) : rollback;
        }

        if (operation.Deploy?.TrafficExposedAt is null)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                PromotionRecommended = true,
                Message = "ECS single-service candidate is steady and ready for observation."
            };
        }

        return new DeployObservation
        {
            Status = WorkflowOperationStatus.Succeeded,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = primaryRevision,
            Message = $"ECS service '{target.CanaryService}' is serving on task definition '{desiredTaskDefinition}'."
        };
    }

    private async Task<DeployObservation> CompleteSingleServiceRollbackAsync(
        WorkflowOperationRecord operation,
        DeployOperationSpec spec,
        AwsEcsAlbDeployTarget target,
        AwsEcsServiceState serviceState,
        CancellationToken cancellationToken)
    {
        var healthyCount = serviceState.RunningCount;
        var registeredCount = serviceState.DesiredCount;
        var healthTargetGroupArn = target.CanaryTargetGroupArn ?? target.StableTargetGroupArn;
        if (!string.IsNullOrWhiteSpace(healthTargetGroupArn))
        {
            var health = await AlbClient.DescribeTargetHealthAsync(healthTargetGroupArn, target.Region, cancellationToken)
                .ConfigureAwait(false);
            healthyCount = health.HealthyCount;
            registeredCount = health.RegisteredCount;
        }

        var functionalQuery = await RollbackDataPlaneCompletion.ProbeFunctionalQueryAsync(
                DataPlaneProbe,
                spec.Parameters,
                cancellationToken)
            .ConfigureAwait(false);
        var identityAuthoritative = !string.IsNullOrWhiteSpace(serviceState.TaskDefinitionArn);
        var identityProven = identityAuthoritative &&
            string.Equals(serviceState.TaskDefinitionArn, spec.CurrentRevision, StringComparison.Ordinal);
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = identityProven,
                ServingIdentityMismatched = identityAuthoritative && !identityProven,
                ServingRevision = serviceState.TaskDefinitionArn,
                HealthyEndpointCount = healthyCount,
                RegisteredEndpointCount = registeredCount,
                FunctionalQuery = functionalQuery,
                RollbackStartedAt = RollbackDataPlaneCompletion.ReadObservationStartedAt(spec.Parameters),
                Window = RollbackDataPlaneCompletion.ReadObservationWindow(spec.Parameters)
            },
            DateTimeOffset.UtcNow);
        return RollbackDataPlaneCompletion.ToDeployObservation(decision, operation.ProviderOperationId);
    }
}
