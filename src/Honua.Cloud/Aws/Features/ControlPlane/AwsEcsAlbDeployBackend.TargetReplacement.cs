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

    // Carrying the parameters also keeps the start time of a target replacement that spans this reading.
    private DeployObservation ObserveUnsettledService(WorkflowOperationRecord operation, DeployObservation observation)
    {
        var spec = operation.Deploy!;
        if (spec.TrafficExposedAt is null)
        {
            return observation;
        }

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
