// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    internal const string StableServiceBehindMessage =
        "The stable ECS service has not settled on the revision that serves traffic. Update it to that revision, wait until it is steady, then submit the deploy again.";

    private static string? DistinctStableService(DeployOperationSpec spec)
    {
        var stableName = GetParameter(spec.Parameters, "aws.ecs.stable_service");
        return string.IsNullOrWhiteSpace(stableName) || string.Equals(stableName, ResolveTarget(spec).CanaryService, StringComparison.Ordinal)
            ? null
            : stableName;
    }

    private static string? CandidateTaskDefinition(WorkflowOperationRecord operation)
        => ReleaseImageDigest.IsImmutable(operation.Deploy!.DesiredRevision)
            ? operation.ProviderOperationId
            : operation.Deploy.DesiredRevision;

    private async Task ReturnTrafficToStableAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        var spec = operation.Deploy!;
        var target = ResolveTarget(spec);
        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision))
        {
            await RestoreStableServiceWhenReadyAsync(operation, spec, target, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (DistinctStableService(spec) is null || await CanStableServiceTakeTrafficAsync(operation, cancellationToken).ConfigureAwait(false))
        {
            await SetCanaryShareAsync(target, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    // Any revision other than the candidate is a better place for traffic than a failed candidate. Whether it is
    // the prior revision is decided when the rollback completes.
    private async Task<bool> CanStableServiceTakeTrafficAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        var spec = operation.Deploy!;
        var target = ResolveTarget(spec);
        var stableName = DistinctStableService(spec)!;
        var stable = await EcsClient.DescribeServiceAsync(target.Cluster!, stableName, target.Region, cancellationToken).ConfigureAwait(false);
        var runsCandidate = string.Equals(stable.TaskDefinitionArn, CandidateTaskDefinition(operation), StringComparison.Ordinal);
        if (runsCandidate && spec.CurrentRevision is { Length: > 0 } prior && !string.Equals(prior, stable.TaskDefinitionArn, StringComparison.Ordinal))
        {
            await EcsClient.UpdateServiceTaskDefinitionAsync(target.Cluster!, stableName, prior, target.Region, cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (IsStillRollingTo(stable, spec.CurrentRevision))
        {
            return false;
        }

        var health = await AlbClient.DescribeTargetHealthAsync(target.StableTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
        return health.HealthyCount > 0;
    }

    private static bool IsStillRollingTo(AwsEcsServiceState service, string? revision)
        => revision is not null &&
            string.Equals(service.TaskDefinitionArn, revision, StringComparison.Ordinal) &&
            !EvaluateDeploymentConvergence(service, revision).IsConverged;

    private static void AppendStableServicePlan(DeployOperationSpec spec, List<string> warnings)
    {
        if (EcsTaskDefinitionRevision.IsRevisionArn(spec.DesiredRevision) && DistinctStableService(spec) is null)
        {
            warnings.Add(
                "No separate aws.ecs.stable_service is configured; the deploy cannot move the stable target group to the new revision, so update its service before the next deploy.");
        }
    }
}
