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

        var functionalQuery = await RollbackDataPlaneCompletion.ProbeFunctionalQueryDetailAsync(
                new RollbackProbeContext(DataPlaneProbe, spec.Parameters, logger),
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
                FunctionalQuery = functionalQuery.Verdict,
                FunctionalQueryDetail = functionalQuery.Detail,
                RollbackStartedAt = RollbackDataPlaneCompletion.ReadObservationStartedAt(spec.Parameters),
                Window = RollbackDataPlaneCompletion.ReadObservationWindow(spec.Parameters)
            },
            DateTimeOffset.UtcNow);
        return RollbackDataPlaneCompletion.ToDeployObservation(decision, operation.ProviderOperationId);
    }
}
