// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Amazon.Runtime;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class AwsEcsAlbDeployBackendTests
{
    [UnitTest]
    public async Task StartAsync_ThrottledTaskDefinitionRampStep_DefersWithoutMovingTraffic()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        albClient.UpdateException = ThrottledElbError();
        var backend = CreateBackend(albClient, new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) });

        var act = () => backend.StartAsync(TaskDefinitionRampStep());

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        CanaryShare(albClient).Should().Be(10);
    }

    [UnitTest]
    public async Task StartAsync_TaskDefinitionRampStep_MovesOnlyTraffic()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };

        var step = await CreateBackend(albClient, ecsClient).StartAsync(TaskDefinitionRampStep());

        step.Status.Should().Be(WorkflowOperationStatus.Submitted);
        CanaryShare(albClient).Should().Be(50);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTest]
    public async Task StartAsync_RampStepAfterAnUnconfirmedPromotion_KeepsAllTrafficOnTheCandidate()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 100);

        var step = await CreateBackend(albClient, new StubAwsEcsClient()).StartAsync(TaskDefinitionRampStep());

        step.Status.Should().Be(WorkflowOperationStatus.Submitted);
        CanaryShare(albClient).Should().Be(100);
    }

    [UnitTest]
    public async Task ObserveAsync_TaskDefinitionDeployWithUnhealthyTargets_RecommendsRollbackInsteadOfPromotion()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = OneUnhealthyTarget() };
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()));

        observation.PromotionRecommended.Should().BeFalse();
        observation.RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task PromoteAsync_UnhealthyCanaryTargets_HoldsTheTrafficShift()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = OneUnhealthyTarget() };
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        var backend = CreateBackend(albClient, ecsClient);

        var act = () => backend.PromoteAsync(CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()));

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        CanaryShare(albClient).Should().Be(10);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTest]
    public async Task PromoteAsync_HealthyTargetsOfThePriorRevision_HoldsTheTrafficShift()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ServiceWithRollouts(("PRIMARY", TaskDefArn, "IN_PROGRESS"), ("ACTIVE", PreviousTaskDefArn, "COMPLETED"))
        };
        var backend = CreateBackend(albClient, ecsClient);

        var act = () => backend.PromoteAsync(CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()));

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        CanaryShare(albClient).Should().Be(10);
    }

    [UnitTest]
    public async Task ObserveAsync_TaskDefinitionRolloutUnsettledForLongerThanTheLimit_RecommendsRollback()
        => (await ObserveRolloutUnsettledForAsync(minutes: 31)).RollbackRecommended.Should().BeTrue();

    [UnitTest]
    public async Task ObserveAsync_TaskDefinitionRolloutUnsettledForLessThanTheLimit_KeepsTheReplacementStart()
    {
        var observation = await ObserveRolloutUnsettledForAsync(minutes: 29);

        observation.RollbackRecommended.Should().BeFalse();
        observation.UpdatedDeployParameters.Should().ContainKey(AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey);
    }

    [UnitTest]
    public async Task ObserveAsync_UnsettledRolloutWithoutHealthyTargets_RecommendsRollbackAfterTheGracePeriod()
    {
        var withoutTargets = new AwsAlbTargetHealthState();

        (await ObserveRolloutUnsettledForAsync(minutes: 5, withoutTargets, replacementMinutes: 2)).RollbackRecommended.Should().BeFalse();
        (await ObserveRolloutUnsettledForAsync(minutes: 5, withoutTargets, replacementMinutes: 4)).RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task StartAsync_TaskDefinitionCanaryRampStepZeroWithStaticEcsWeight_RoutesCurrentStepWeight()
    {
        var albClient = new StubAwsAlbClient();
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(PreviousTaskDefArn) };
        var operation = TaskDefinitionRampWithStaticEcsWeight(currentStepIndex: 0);

        var submission = await CreateBackend(albClient, ecsClient).StartAsync(operation);

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        CanaryShare(albClient).Should().Be(5);
        submission.Message.Should().Contain("5%");
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_TaskDefinitionCanaryRampStepZeroWithStaticEcsWeight_RoutesCurrentStepWeight()
    {
        var albClient = new StubAwsAlbClient();
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(PreviousTaskDefArn) };
        var operation = TaskDefinitionRampWithStaticEcsWeight(currentStepIndex: 0);

        var submission = await CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(operation, CancellationToken.None);

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        CanaryShare(albClient).Should().Be(5);
    }

    [UnitTest]
    public async Task ObserveAsync_TaskDefinitionCanaryRampWithStaticEcsWeight_RecommendsPromotionAtCurrentStepWeight()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 50);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        var operation = TaskDefinitionRampWithStaticEcsWeight(currentStepIndex: 1, WorkflowOperationStatus.Reconciling);

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(operation);

        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        observation.PromotionRecommended.Should().BeTrue();
        observation.Message.Should().Contain("50%");
    }

    [UnitTest]
    public async Task ObserveAsync_TaskDefinitionCanaryRampWithStaticEcsWeightAtStaleStaticShare_DoesNotRecommendPromotion()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        var operation = TaskDefinitionRampWithStaticEcsWeight(currentStepIndex: 1, WorkflowOperationStatus.Reconciling);

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(operation);

        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        observation.PromotionRecommended.Should().BeFalse();
    }

    private static WorkflowOperationRecord TaskDefinitionRampWithStaticEcsWeight(
        int currentStepIndex,
        WorkflowOperationStatus status = WorkflowOperationStatus.Submitted)
    {
        var stepWeights = new[] { 5, 50, 100 };
        var parameters = CanaryParameters();
        parameters["aws.ecs.canary_weight_percentage"] = "10";
        parameters["deployment.canary_weight_percentage"] =
            stepWeights[currentStepIndex].ToString(CultureInfo.InvariantCulture);
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn,
            parameters: parameters,
            status: status);
        return operation with
        {
            Deploy = operation.Deploy! with
            {
                TrafficExposedAt = currentStepIndex > 0 ? DateTimeOffset.UtcNow.AddMinutes(-5) : null,
                CanaryRamp = new CanaryRampSpec
                {
                    StepWeights = stepWeights,
                    CurrentStepIndex = currentStepIndex,
                    StepBakeDuration = TimeSpan.FromMinutes(5)
                }
            }
        };
    }

    private static async Task<DeployObservation> ObserveRolloutUnsettledForAsync(
        int minutes, AwsAlbTargetHealthState? targetHealth = null, int replacementMinutes = 1)
    {
        var parameters = CanaryParameters();
        parameters[AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-minutes).ToString("O", CultureInfo.InvariantCulture);
        parameters[AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-replacementMinutes).ToString("O", CultureInfo.InvariantCulture);
        var albClient = new StubAwsAlbClient { TargetHealth = targetHealth ?? HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ServiceWithRollouts(("PRIMARY", TaskDefArn, "IN_PROGRESS")) };
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn, parameters: parameters, status: WorkflowOperationStatus.Reconciling);

        return await CreateBackend(albClient, ecsClient).ObserveAsync(
            operation with { Deploy = operation.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-minutes) } });
    }

    private static WorkflowOperationRecord TaskDefinitionRampStep()
    {
        var parameters = CanaryParameters();
        parameters["deployment.canary_weight_percentage"] = "50";
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn, parameters: parameters, status: WorkflowOperationStatus.Reconciling);
        return operation with
        {
            Deploy = operation.Deploy! with
            {
                TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                CanaryRamp = new CanaryRampSpec
                {
                    StepWeights = [10, 50, 100],
                    CurrentStepIndex = 1,
                    StepBakeDuration = TimeSpan.FromMinutes(5)
                }
            }
        };
    }

    private static AmazonServiceException ThrottledElbError()
        => new("Rate exceeded") { StatusCode = System.Net.HttpStatusCode.ServiceUnavailable, ErrorCode = "ThrottlingException" };

    private static AwsAlbTargetHealthState OneUnhealthyTarget()
        => new()
        {
            Targets =
            [
                new AwsAlbTargetHealth { TargetId = "target-0", State = "healthy" },
                new AwsAlbTargetHealth { TargetId = "target-1", State = "unhealthy" }
            ]
        };
}
