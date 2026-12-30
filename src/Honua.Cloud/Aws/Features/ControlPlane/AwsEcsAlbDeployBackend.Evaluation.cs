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
    private static AwsAlbTargetGroupWeight[] BuildWeights(
        string canaryTargetGroupArn,
        int canaryWeight,
        string stableTargetGroupArn,
        int stableWeight)
        =>
        [
            new AwsAlbTargetGroupWeight { TargetGroupArn = canaryTargetGroupArn, Weight = canaryWeight },
            new AwsAlbTargetGroupWeight { TargetGroupArn = stableTargetGroupArn, Weight = stableWeight }
        ];

    private static AwsAlbWeightSummary SummarizeAlbWeights(
        AwsAlbListenerRuleState state,
        AwsEcsAlbDeployTarget target)
    {
        var canaryShare = 0;
        var stableShare = 0;
        var hasUnexpectedTargets = false;
        foreach (var entry in state.TargetGroupWeights)
        {
            if (string.Equals(entry.TargetGroupArn, target.CanaryTargetGroupArn, StringComparison.OrdinalIgnoreCase))
            {
                canaryShare = entry.Weight;
            }
            else if (string.Equals(entry.TargetGroupArn, target.StableTargetGroupArn, StringComparison.OrdinalIgnoreCase))
            {
                stableShare = entry.Weight;
            }
            else if (entry.Weight != 0)
            {
                // A third target group with non-zero weight breaks the canary/stable
                // contract because traffic could leak to a target the controller does
                // not own. Zero-weighted strays are tolerated; they receive nothing.
                hasUnexpectedTargets = true;
            }
        }

        return new AwsAlbWeightSummary
        {
            CanaryShare = canaryShare,
            StableShare = stableShare,
            Sum = canaryShare + stableShare,
            HasUnexpectedTargets = hasUnexpectedTargets
        };
    }

    private static AwsEcsDeploymentConvergence EvaluateDeploymentConvergence(
        AwsEcsServiceState state,
        string desiredTaskDefinitionArn)
    {
        // Some service shapes (CODE_DEPLOY, services without rolling-update history)
        // return no per-deployment entries. Fall back to the aggregate counts the
        // service exposes; the runbook documents this as best-effort because ECS is
        // not advertising deployment-level signal.
        if (state.Deployments.Count == 0)
        {
            var taskDefMatches = string.Equals(state.TaskDefinitionArn, desiredTaskDefinitionArn, StringComparison.Ordinal);
            if (!taskDefMatches)
            {
                return new AwsEcsDeploymentConvergence
                {
                    IsConverged = false,
                    Reason = $"service is reporting task definition '{state.TaskDefinitionArn ?? "<unknown>"}' instead of the desired '{desiredTaskDefinitionArn}'",
                    PrimaryTaskDefinitionArn = state.TaskDefinitionArn
                };
            }

            var aggregateConverged = state.RunningCount >= state.DesiredCount && state.PendingCount == 0;
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = aggregateConverged,
                Reason = aggregateConverged
                    ? "service is at steady state on the desired task definition"
                    : $"service is still rolling (running={state.RunningCount}, desired={state.DesiredCount}, pending={state.PendingCount})",
                PrimaryTaskDefinitionArn = state.TaskDefinitionArn
            };
        }

        var primary = PrimaryDeployment(state);

        if (primary == null)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = "ECS did not return a PRIMARY deployment for this service",
                PrimaryTaskDefinitionArn = state.TaskDefinitionArn
            };
        }

        if (!string.Equals(primary.TaskDefinitionArn, desiredTaskDefinitionArn, StringComparison.Ordinal))
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment is on task definition '{primary.TaskDefinitionArn ?? "<unknown>"}' instead of the desired '{desiredTaskDefinitionArn}'",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        // RolloutState is null for non-rolling-update deployment types and for
        // services behind a Classic Load Balancer; treat null as no signal and
        // rely on counts. IN_PROGRESS / FAILED are explicit reasons to keep
        // the operation in Reconciling.
        if (!string.IsNullOrEmpty(primary.RolloutState) &&
            !string.Equals(primary.RolloutState, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            var reasonSuffix = string.IsNullOrEmpty(primary.RolloutStateReason)
                ? string.Empty
                : $" ({primary.RolloutStateReason})";
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment rollout state is '{primary.RolloutState}'{reasonSuffix}",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        if (primary.RunningCount < primary.DesiredCount || primary.PendingCount > 0)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment is still rolling (running={primary.RunningCount}, desired={primary.DesiredCount}, pending={primary.PendingCount})",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        // Old ACTIVE deployments still serving tasks mean traffic could land on a
        // previous task definition. The PRIMARY may be at steady state but the
        // rollout is not yet complete until those drain.
        var lingeringActive = state.Deployments.Count(deployment =>
            string.Equals(deployment.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase) &&
            deployment.RunningCount > 0);

        if (lingeringActive > 0)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"{lingeringActive} ACTIVE deployment{(lingeringActive == 1 ? string.Empty : "s")} still serving tasks on a previous task definition",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        return new AwsEcsDeploymentConvergence
        {
            IsConverged = true,
            Reason = "PRIMARY deployment is at steady state",
            PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
        };
    }

    private static bool IsCanaryDeploymentSettled(AwsEcsServiceState state)
    {
        // After the listener rule shifts to stable=100 the canary service receives no
        // traffic, so the rollback is effectively complete once ECS has
        // finished any in-flight rolling update. PendingCount == 0 means the service is
        // at steady state; running tasks may remain warm for the next rollout. An
        // INACTIVE service is a synthetic steady state too — there are no tasks to
        // settle.
        if (string.Equals(state.Status, "INACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return state.PendingCount == 0;
    }

    private static AwsEcsAlbDeployTarget ResolveTarget(DeployOperationSpec spec)
    {
        var parameters = spec.Parameters;
        return new AwsEcsAlbDeployTarget
        {
            Region = GetParameter(parameters, "aws.region"),
            Cluster = GetParameter(parameters, "aws.ecs.cluster"),
            CanaryService = GetParameter(parameters, "aws.ecs.canary_service")
                ?? GetParameter(parameters, "aws.ecs.service")
                ?? spec.TargetName,
            ListenerRuleArn = GetParameter(parameters, "aws.alb.listener_rule_arn"),
            CanaryTargetGroupArn = GetParameter(parameters, "aws.alb.canary_target_group_arn"),
            StableTargetGroupArn = GetParameter(parameters, "aws.alb.stable_target_group_arn")
        };
    }

    private static void EnsureValidTarget(AwsEcsAlbDeployTarget target, bool requireAlbRouting = true)
    {
        if (string.IsNullOrWhiteSpace(target.Cluster) ||
            string.IsNullOrWhiteSpace(target.CanaryService) ||
            (requireAlbRouting &&
             (string.IsNullOrWhiteSpace(target.ListenerRuleArn) ||
              string.IsNullOrWhiteSpace(target.CanaryTargetGroupArn) ||
              string.IsNullOrWhiteSpace(target.StableTargetGroupArn))))
        {
            throw new InvalidOperationException("AWS ECS/ALB deploy target is missing cluster, canary service, listener rule, or target group metadata.");
        }
    }

    private static string? GetParameter(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static bool TryResolveCanaryWeightPercentage(
        DeployOperationSpec spec,
        out int? weight,
        out string? error)
    {
        if (spec.CanaryRamp is { IsValid: true } ramp)
        {
            weight = ramp.CurrentStepWeight is int stepWeight and < 100 ? stepWeight : null;
            error = null;
            return true;
        }

        return TryParseStaticCanaryWeightPercentage(spec.Parameters, out weight, out error);
    }

    private static bool TryParseStaticCanaryWeightPercentage(
        IReadOnlyDictionary<string, string> parameters,
        out int? weight,
        out string? error)
    {
        var rawValue = GetParameter(parameters, "aws.ecs.canary_weight_percentage")
            ?? GetParameter(parameters, "deployment.canary_weight_percentage");
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            weight = null;
            error = null;
            return true;
        }

        if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPercentage))
        {
            weight = null;
            error = "AWS ECS/ALB canary weight must be an integer percentage between 1 and 99.";
            return false;
        }

        if (parsedPercentage <= 0 || parsedPercentage >= 100)
        {
            weight = null;
            error = "AWS ECS/ALB canary weight must be greater than 0 and less than 100 percent.";
            return false;
        }

        weight = parsedPercentage;
        error = null;
        return true;
    }

    private static Activity? StartActivity(string activityName, WorkflowOperationRecord operation, AwsEcsAlbDeployTarget target)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity(activityName, ActivityKind.Internal);
        if (activity == null)
        {
            return null;
        }

        activity.SetTag(HonuaTelemetry.Tags.Operation, AdapterBackendName);
        activity.SetTag(ControlPlaneTelemetry.Tags.Backend, AdapterBackendName);
        activity.SetTag(ControlPlaneTelemetry.Tags.TargetKind, DeployTargetKind.AwsEcs.ToString());
        activity.SetTag("honua.controlplane.operation_id", operation.OperationId);
        if (operation.Deploy is { } deploy)
        {
            activity.SetTag("honua.controlplane.target_id", deploy.TargetId);
        }

        if (!string.IsNullOrWhiteSpace(target.Cluster))
        {
            activity.SetTag("honua.controlplane.aws.ecs.cluster", target.Cluster);
        }

        if (!string.IsNullOrWhiteSpace(target.CanaryService))
        {
            activity.SetTag("honua.controlplane.aws.ecs.canary_service", target.CanaryService);
        }

        return activity;
    }

    private sealed record AwsEcsAlbDeployTarget
    {
        public string? Region { get; init; }

        public string? Cluster { get; init; }

        public string? CanaryService { get; init; }

        public string? ListenerRuleArn { get; init; }

        public string? CanaryTargetGroupArn { get; init; }

        public string? StableTargetGroupArn { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(9089, LogLevel.Information, "Submitted ECS/ALB deploy workflow operation {OperationId} for target {TargetId} ({Cluster}:{CanaryService}) to task definition {DesiredRevision}")]
        public static partial void OperationSubmitted(ILogger logger, string operationId, string targetId, string cluster, string canaryService, string desiredRevision);

        [LoggerMessage(9090, LogLevel.Warning, "Rollback requested for ECS/ALB workflow operation {OperationId} targeting {TargetId} ({Cluster}:{CanaryService})")]
        public static partial void RollbackRequested(ILogger logger, string operationId, string targetId, string cluster, string canaryService);

        [LoggerMessage(9091, LogLevel.Information, "Promotion completed for ECS/ALB workflow operation {OperationId} targeting {TargetId} ({Cluster}:{CanaryService}) to task definition {DesiredRevision}")]
        public static partial void PromotionCompleted(ILogger logger, string operationId, string targetId, string cluster, string canaryService, string desiredRevision);

        [LoggerMessage(9092, LogLevel.Warning, "ECS/ALB state lookup failed for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void StateLookupFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9093, LogLevel.Debug, "Observed ECS/ALB canary service {CanaryService}: running={RunningCount} desired={DesiredCount} canaryWeight={CanaryWeight}")]
        public static partial void StateObserved(ILogger logger, string canaryService, int runningCount, int desiredCount, int canaryWeight);

        [LoggerMessage(9094, LogLevel.Warning, "ECS/ALB submission failed for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void SubmissionFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9095, LogLevel.Information, "Restored ALB listener-rule weights after a failed ECS/ALB submission for workflow operation {OperationId} targeting {TargetId} (rule {ListenerRuleArn})")]
        public static partial void AlbWeightsRestored(ILogger logger, string operationId, string targetId, string listenerRuleArn);

        [LoggerMessage(9096, LogLevel.Error, "Failed to restore ALB listener-rule weights after a failed ECS/ALB submission for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void AlbWeightRestoreFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9099, LogLevel.Warning, "Refused ECS/ALB workflow operation {OperationId} targeting {TargetId}: the task definition is not a revision of the service's own family")]
        public static partial void RevisionOutsideServiceFamily(ILogger logger, string operationId, string targetId);
    }
}
