// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    internal const string TargetReplacementStartedAtParameterKey = "aws.ecs.target_replacement.started_at";

    // ECS replaces a task whose target failed its checks, and that target is deregistered (draining) before most
    // polls can see it unhealthy. A failing candidate can therefore look like a routine replacement for ever, so the
    // wait covers one health-check cycle plus task start-up and no more.
    internal static readonly TimeSpan TargetReplacementGracePeriod = TimeSpan.FromMinutes(3);

    internal const string ServiceUnsettledSinceParameterKey = "aws.ecs.service_unsettled.since";

    // Longer than the replacement grace period, because adding capacity also takes the service out of steady state.
    internal static readonly TimeSpan UnsettledServiceLimit = TimeSpan.FromMinutes(15);

    // A task definition deploy carries traffic during its whole first rollout, which also drains the replaced tasks.
    internal static readonly TimeSpan UnsettledTaskDefinitionRolloutLimit = TimeSpan.FromMinutes(30);

    private static DeployObservation ObserveTargetReplacement(
        WorkflowOperationRecord operation,
        string? observedRevision,
        DeployObservation rollback)
    {
        var parameters = rollback.UpdatedDeployParameters ?? WithoutUnsettledTime(operation.Deploy!.Parameters);
        var now = DateTimeOffset.UtcNow;
        if (ReadTimestamp(parameters, TargetReplacementStartedAtParameterKey) is not { } startedAt)
        {
            return WaitingForTargetReplacement(operation, observedRevision,
                new Dictionary<string, string>(parameters, StringComparer.Ordinal)
                {
                    [TargetReplacementStartedAtParameterKey] = now.ToString("O", CultureInfo.InvariantCulture)
                });
        }

        return now - startedAt > TargetReplacementGracePeriod
            ? rollback with
            {
                ObservedRevision = observedRevision,
                Message = "ECS load balancer targets stayed short of the desired count after the replacement grace period; rollback is required."
            }
            : WaitingForTargetReplacement(operation, observedRevision, parameters);
    }

    private static DeployObservation ForgetTargetReplacementUnlessWaiting(DeployOperationSpec spec, DeployObservation observation)
    {
        if (observation.UpdatedDeployParameters is not null ||
            !(spec.Parameters.ContainsKey(TargetReplacementStartedAtParameterKey) ||
              spec.Parameters.ContainsKey(ServiceUnsettledSinceParameterKey)))
        {
            return observation;
        }

        var parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal);
        parameters.Remove(TargetReplacementStartedAtParameterKey);
        parameters.Remove(ServiceUnsettledSinceParameterKey);
        return observation with { UpdatedDeployParameters = parameters };
    }

    private static bool IsStartingWithoutServingTasks(DeployOperationSpec spec, AwsEcsServiceState canaryServiceState)
        => CanStartWithTrafficOnStable(spec) &&
           (canaryServiceState.RunningCount == 0 || canaryServiceState.DesiredCount <= 0);

    private static bool CanStartWithTrafficOnStable(DeployOperationSpec spec)
        => !ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && DistinctStableService(spec) is not null;

    private static bool HasNonZeroCanaryWeight(AwsAlbListenerRuleState originalRuleState, AwsEcsAlbDeployTarget target)
        => !SummarizeAlbWeights(originalRuleState, target).MatchesExpectedShare(0);

    private static string FormatHeldSubmissionMessage(AwsEcsAlbDeployTarget target, DeployOperationSpec spec)
        => $"ECS canary service '{target.CanaryService}' has no serving tasks yet for task definition '{spec.DesiredRevision}' with traffic held on stable.";

    private static string FormatRoutedSubmissionMessage(
        AwsEcsAlbDeployTarget target, DeployOperationSpec spec, int? canaryWeight)
        => canaryWeight.HasValue
            ? $"ECS canary service '{target.CanaryService}' is routing {canaryWeight.Value}% of traffic to task definition '{spec.DesiredRevision}'."
            : $"ECS canary service '{target.CanaryService}' is moving 100% of traffic to task definition '{spec.DesiredRevision}'.";

    // A candidate that has carried traffic is at zero because someone returned the traffic to stable, so it stays there.
    private static bool AwaitsFirstTraffic(WorkflowOperationRecord operation, AwsAlbWeightSummary albWeights)
        => operation is
        {
            Status: WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling,
            Deploy: { TrafficExposedAt: null, Protection: null, ManualPromotionPending: false } spec
        } && CanStartWithTrafficOnStable(spec) && albWeights.MatchesExpectedShare(0);

    private async Task<DeployObservation> ObserveUnsettledCanaryAsync(
        ZeroTrafficObservationContext context, AwsAlbWeightSummary albWeights, CancellationToken cancellationToken)
    {
        var spec = context.Operation.Deploy!;
        var zeroTrafficTaskDefinition = CanStartWithTrafficOnStable(spec) && albWeights.MatchesExpectedShare(0);
        var unsettled = new DeployObservation
        {
            Status = zeroTrafficTaskDefinition && spec.TrafficExposedAt is null
                ? WorkflowOperationStatus.Submitted
                : WorkflowOperationStatus.Reconciling,
            ProviderOperationId = context.Operation.ProviderOperationId,
            ObservedRevision = context.PrimaryRevision,
            Message = $"ECS canary service '{context.Target.CanaryService}' is reconciling: {context.Reason} (canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare})."
        };
        return zeroTrafficTaskDefinition
            ? ObserveBoundedWait(context.Operation, unsettled)
            : await ObserveUnsettledTargetsAsync(context.Operation, unsettled, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeployObservation> ObserveZeroTrafficTaskDefinitionAsync(
        ZeroTrafficObservationContext context, CancellationToken cancellationToken)
    {
        if (context.DesiredCount <= 0)
        {
            return ObserveBoundedWait(context.Operation, ZeroTrafficWaitingObservation(context,
                $"ECS canary service '{context.Target.CanaryService}' has a desired count of 0; scale it up so the candidate can take traffic."));
        }

        var spec = context.Operation.Deploy!;
        var health = await AlbClient.DescribeTargetHealthAsync(
                context.Target.CanaryTargetGroupArn!, context.Target.Region, cancellationToken)
            .ConfigureAwait(false);
        if (health.HealthyCount >= context.DesiredCount)
        {
            try
            {
                await EnsureAlarmAdmissionAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (DeployAdmissionBlockedException ex)
            {
                return ObserveBoundedWait(context.Operation, ZeroTrafficWaitingObservation(context, ex.Message));
            }

            var share = context.DesiredCanaryWeight ?? 100;
            await SetCanaryShareAsync(context.Target, share, cancellationToken).ConfigureAwait(false);
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = context.Operation.ProviderOperationId,
                ObservedRevision = context.PrimaryRevision,
                Message = $"ECS canary service '{context.Target.CanaryService}' is now healthy and routing {share}% of traffic to task definition '{context.DesiredTaskDefinition}'."
            };
        }

        return ObserveBoundedWait(
            context.Operation,
            ZeroTrafficWaitingObservation(context, "ECS candidate is waiting for healthy load balancer targets before taking traffic."));
    }

    private static DeployObservation ZeroTrafficWaitingObservation(ZeroTrafficObservationContext context, string message)
        => new()
        {
            Status = context.Operation.Deploy!.TrafficExposedAt is null
                ? WorkflowOperationStatus.Submitted
                : WorkflowOperationStatus.Reconciling,
            ProviderOperationId = context.Operation.ProviderOperationId,
            ObservedRevision = context.PrimaryRevision,
            Message = message
        };

    private sealed record ZeroTrafficObservationContext
    {
        public required WorkflowOperationRecord Operation { get; init; }
        public required AwsEcsAlbDeployTarget Target { get; init; }
        public int? DesiredCanaryWeight { get; init; }
        public required string DesiredTaskDefinition { get; init; }
        public string? PrimaryRevision { get; init; }
        public int DesiredCount { get; init; }
        public string? Reason { get; init; }
    }

    // Carrying the parameters also keeps the start time of a target replacement that spans this reading.
    private DeployObservation ObserveUnsettledService(WorkflowOperationRecord operation, DeployObservation observation)
        => operation.Deploy!.TrafficExposedAt is null
            ? observation
            : ObserveBoundedWait(operation, observation);

    // Bounds both unsettled rollouts and zero-traffic cold-start waits so permanently unhealthy targets never stall.
    private DeployObservation ObserveBoundedWait(WorkflowOperationRecord operation, DeployObservation observation)
    {
        var spec = operation.Deploy!;
        if (ReadTimestamp(spec.Parameters, ServiceUnsettledSinceParameterKey) is not { } unsettledSince)
        {
            return observation with
            {
                UpdatedDeployParameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal)
                {
                    [ServiceUnsettledSinceParameterKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                }
            };
        }

        var limit = RequiresCheckpoint(operation) ? UnsettledServiceLimit : UnsettledTaskDefinitionRolloutLimit;
        return DateTimeOffset.UtcNow - unsettledSince > limit
            ? observation with { RollbackRecommended = true, Message = "The ECS service did not return to steady state in time; rollback is required." }
            : observation with { UpdatedDeployParameters = spec.Parameters };
    }

    // Without any healthy target the candidate fails all of its traffic, so it gets the short replacement grace period
    // instead of the time allowed for a rollout. The rollout time keeps running meanwhile.
    private async Task<DeployObservation> ObserveUnsettledTargetsAsync(
        WorkflowOperationRecord operation, DeployObservation observation, CancellationToken cancellationToken)
    {
        var unsettled = ObserveUnsettledService(operation, observation);
        var target = ResolveTarget(operation.Deploy!);
        var targetGroupArn = target.CanaryTargetGroupArn ?? target.StableTargetGroupArn;
        if (operation.Deploy!.TrafficExposedAt is null || unsettled.RollbackRecommended || string.IsNullOrWhiteSpace(targetGroupArn))
        {
            return unsettled;
        }

        var health = await AlbClient.DescribeTargetHealthAsync(targetGroupArn, target.Region, cancellationToken).ConfigureAwait(false);
        return health.HealthyCount > 0
            ? unsettled
            : ObserveTargetReplacement(operation, observation.ObservedRevision, unsettled with { RollbackRecommended = true });
    }

    private enum CandidateReadiness
    {
        Ready,
        Replacing,
        Unhealthy
    }

    private static CandidateReadiness EvaluateCandidateReadiness(
        AwsEcsServiceState service,
        string candidateRevision,
        AwsAlbTargetHealthState? health)
    {
        var convergence = EvaluateDeploymentConvergence(service, candidateRevision);
        if (service.DesiredCount <= 0 ||
            HasFailedRollout(service, candidateRevision) ||
            !string.Equals(convergence.PrimaryTaskDefinitionArn, candidateRevision, StringComparison.Ordinal))
        {
            return CandidateReadiness.Unhealthy;
        }

        if (!convergence.IsConverged)
        {
            return health is null || HasNoFailingTarget(health) ? CandidateReadiness.Replacing : CandidateReadiness.Unhealthy;
        }

        var healthyCount = health?.HealthyCount ?? service.RunningCount;
        if (healthyCount >= service.DesiredCount)
        {
            return CandidateReadiness.Ready;
        }

        return health is { IsReplacingTargets: true } ? CandidateReadiness.Replacing : CandidateReadiness.Unhealthy;
    }

    private async Task EnsureCandidateReadyForAllTrafficAsync(
        WorkflowOperationRecord operation, AwsEcsAlbDeployTarget target, CancellationToken cancellationToken)
    {
        var service = await EcsClient.DescribeServiceAsync(target.Cluster!, target.CanaryService!, target.Region, cancellationToken).ConfigureAwait(false);
        var health = await AlbClient.DescribeTargetHealthAsync(target.CanaryTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
        if (EvaluateCandidateReadiness(service, CandidateTaskDefinition(operation)!, health) != CandidateReadiness.Ready)
        {
            throw new DeployAdmissionBlockedException(
                "Promotion is held until the canary service runs only the candidate and every task has a healthy load balancer target.");
        }
    }

    private static bool HasNoFailingTarget(AwsAlbTargetHealthState health)
        => health.Targets.All(target => target.State is { } state && PassingTargetStates.Contains(state));

    private static readonly HashSet<string> PassingTargetStates = new(StringComparer.OrdinalIgnoreCase) { "healthy", "initial", "draining" };

    private static DeployObservation WaitingForTargetReplacement(
        WorkflowOperationRecord operation,
        string? observedRevision,
        IReadOnlyDictionary<string, string> parametersWithReplacementStart)
        => new()
        {
            Status = WorkflowOperationStatus.Reconciling,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = observedRevision,
            Message = "ECS is replacing load balancer targets; waiting for the new targets' first health checks.",
            UpdatedDeployParameters = parametersWithReplacementStart
        };

    private static Dictionary<string, string> WithoutUnsettledTime(IReadOnlyDictionary<string, string> parameters)
    {
        var remaining = new Dictionary<string, string>(parameters, StringComparer.Ordinal);
        remaining.Remove(ServiceUnsettledSinceParameterKey);
        return remaining;
    }

    private static DateTimeOffset? ReadTimestamp(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var raw) &&
           DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt)
            ? startedAt
            : null;
}
