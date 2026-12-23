// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.ECS;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ReleaseImageConvergenceTests
{
    public enum EcsServiceLayout
    {
        CanaryWithStableService,
        SingleService
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_ExposedCandidateReplacingATarget_WaitsInsteadOfRollingBack(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];

        var observation = await Backend(alb, ecs).ObserveAsync(exposed);

        observation.RollbackRecommended.Should().BeFalse();
        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        observation.UpdatedDeployParameters.Should().ContainKey(AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey);
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_TargetReplacementOutlastingGracePeriod_RecommendsRollback(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];
        var replacementStartedBeforeGrace = DateTimeOffset.UtcNow
            - AwsEcsAlbDeployBackend.TargetReplacementGracePeriod - TimeSpan.FromSeconds(1);

        var observation = await Backend(alb, ecs).ObserveAsync(
            WithTargetReplacementStartedAt(exposed, replacementStartedBeforeGrace));

        observation.RollbackRecommended.Should().BeTrue();
        observation.UpdatedDeployParameters.Should().NotContainKey(AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey);
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_TargetReplacementWithinGracePeriod_KeepsWaitingFromTheFirstReading(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];
        var firstReading = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30);
        var replacing = WithTargetReplacementStartedAt(exposed, firstReading);

        var observation = await Backend(alb, ecs).ObserveAsync(replacing);

        observation.RollbackRecommended.Should().BeFalse();
        observation.UpdatedDeployParameters.Should().Contain(
            AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey,
            replacing.Deploy!.Parameters[AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey]);
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_TargetReplacementCompleted_ClearsTheReplacementStart(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);

        var observation = await Backend(alb, ecs).ObserveAsync(
            WithTargetReplacementStartedAt(exposed, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30)));

        observation.RollbackRecommended.Should().BeFalse();
        observation.UpdatedDeployParameters.Should().NotBeNull();
        observation.UpdatedDeployParameters.Should().NotContainKey(AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey);
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_ExposedCandidateWithAFailedTarget_RecommendsRollback(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "unhealthy"];

        var observation = await Backend(alb, ecs).ObserveAsync(exposed);

        observation.RollbackRecommended.Should().BeTrue();
    }

    [Fact]
    public async Task EcsActivation_TransientServiceUpdateFailure_DefersTheStepForRetry()
    {
        var ecs = new DigestEcsClient { UpdateServiceException = TransientEcsError() };
        var alb = new DigestAlbClient();
        var backend = Backend(alb, ecs);
        var operation = EcsOperation(Digest);
        var checkpoint = await backend.PrepareCheckpointAsync(operation, CancellationToken.None);

        var act = () => backend.ActivateCheckpointAsync(Checkpointed(operation, checkpoint), CancellationToken.None);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        alb.UpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task EcsProtection_TransientStableUpdateFailure_DefersTheHandoffForRetry()
    {
        var ecs = new DigestEcsClient();
        var backend = Backend(new DigestAlbClient(), ecs);
        var operation = EcsOperation(Digest);
        var persisted = Checkpointed(operation, await backend.PrepareCheckpointAsync(operation, CancellationToken.None));
        await backend.ActivateCheckpointAsync(persisted, CancellationToken.None);
        await backend.PromoteAsync(persisted);
        ecs.UpdateServiceException = TransientEcsError();

        var act = () => backend.CompleteProtectionAsync(persisted);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        ecs.StableTaskDefinition.Should().Be(CurrentTaskDef);
    }

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_ServiceRollingBetweenReplacementReadings_KeepsTheReplacementStart(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        var replacing = WithTargetReplacementStartedAt(exposed, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2));
        ecs.RolloutState = "IN_PROGRESS";

        var observation = await Backend(alb, ecs).ObserveAsync(replacing);

        observation.RollbackRecommended.Should().BeFalse();
        (observation.UpdatedDeployParameters ?? replacing.Deploy!.Parameters).Should().Contain(
            AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey,
            replacing.Deploy!.Parameters[AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey]);
    }

    [Fact]
    public async Task EcsObservation_ExposedServiceUnsettledForLessThanTheLimit_KeepsWaiting()
        => (await ObserveUnsettledServiceAsync(unsettledMinutes: 14)).RollbackRecommended.Should().BeFalse();

    [Fact]
    public async Task EcsObservation_ExposedServiceUnsettledForLongerThanTheLimit_RollsBack()
        => (await ObserveUnsettledServiceAsync(unsettledMinutes: 16)).RollbackRecommended.Should().BeTrue();

    [Theory]
    [InlineData(EcsServiceLayout.CanaryWithStableService)]
    [InlineData(EcsServiceLayout.SingleService)]
    public async Task EcsObservation_UnsettledServiceWithoutHealthyTargets_RollsBackAfterTheGracePeriod(EcsServiceLayout layout)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), layout);
        ecs.RolloutState = "IN_PROGRESS";
        alb.HealthyTargets = 0;

        var first = await Backend(alb, ecs).ObserveAsync(exposed);
        var expired = await Backend(alb, ecs).ObserveAsync(
            WithTargetReplacementStartedAt(exposed, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(4)));

        first.RollbackRecommended.Should().BeFalse();
        first.UpdatedDeployParameters.Should().ContainKeys(
            AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey, AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey);
        expired.RollbackRecommended.Should().BeTrue();
    }

    private static async Task<DeployObservation> ObserveUnsettledServiceAsync(int unsettledMinutes)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), EcsServiceLayout.CanaryWithStableService);
        ecs.RolloutState = "IN_PROGRESS";
        var first = await Backend(alb, ecs).ObserveAsync(exposed);
        first.UpdatedDeployParameters.Should().ContainKey(AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey);

        return await Backend(alb, ecs).ObserveAsync(exposed with
        {
            Deploy = exposed.Deploy! with
            {
                Parameters = new Dictionary<string, string>(first.UpdatedDeployParameters!, StringComparer.Ordinal)
                {
                    [AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] = DateTimeOffset.UtcNow.AddMinutes(-unsettledMinutes)
                        .ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                }
            }
        });
    }

    private static AmazonECSException TransientEcsError()
        => new("Rate exceeded") { StatusCode = System.Net.HttpStatusCode.ServiceUnavailable, ErrorCode = "ThrottlingException" };

    private static async Task<WorkflowOperationRecord> ExposedCandidateAsync(AwsEcsAlbDeployBackend backend, EcsServiceLayout layout)
    {
        var parameters = EcsParameters();
        if (layout == EcsServiceLayout.SingleService)
        {
            parameters.Remove("aws.ecs.stable_service");
        }

        var operation = EcsOperation(Digest, parameters);
        var persisted = Checkpointed(operation, await backend.PrepareCheckpointAsync(operation, CancellationToken.None));
        await backend.ActivateCheckpointAsync(persisted, CancellationToken.None);
        await backend.PromoteAsync(persisted);
        return persisted with
        {
            Status = WorkflowOperationStatus.Reconciling,
            Deploy = persisted.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow }
        };
    }

    private static WorkflowOperationRecord WithTargetReplacementStartedAt(WorkflowOperationRecord operation, DateTimeOffset startedAt)
        => operation with
        {
            Deploy = operation.Deploy! with
            {
                Parameters = new Dictionary<string, string>(operation.Deploy.Parameters, StringComparer.Ordinal)
                {
                    [AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey] =
                        startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                }
            }
        };
}
