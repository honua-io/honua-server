// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ReleaseImageConvergenceTests
{
    [Fact]
    public async Task EcsRampStep_ThrottledRuleLookup_DefersTheStepForRetry()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var ramping = await RampingCandidateAsync(Backend(alb, ecs));
        alb.RuleLookupException = TransientEcsError();

        var act = () => Backend(alb, ecs).StartAsync(ramping);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        (await CanaryWeightAsync(alb)).Should().Be(10);
    }

    [Fact]
    public async Task EcsRampStep_ReplacingACandidateTask_HoldsTheStepForObservation()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var ramping = await RampingCandidateAsync(Backend(alb, ecs));
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];

        var act = () => Backend(alb, ecs).StartAsync(ramping);

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        (await CanaryWeightAsync(alb)).Should().Be(10);
    }

    [Fact]
    public async Task EcsRampStep_UnsettledCanaryWithoutHealthyTargets_HoldsTheStepForTheGracePeriod()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var ramping = await RampingCandidateAsync(Backend(alb, ecs));
        alb.HealthyTargets = 0;
        alb.OtherTargetStates = ["initial"];
        ecs.RolloutState = "IN_PROGRESS";

        var act = () => Backend(alb, ecs).StartAsync(ramping);

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        (await CanaryWeightAsync(alb)).Should().Be(10);
    }

    [Theory]
    [InlineData("unhealthy", "COMPLETED")]
    [InlineData("unhealthy", "IN_PROGRESS")]
    [InlineData("initial", "FAILED")]
    public async Task EcsRampStep_FailedCandidate_StillFailsTheStep(string otherTargetState, string rolloutState)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var ramping = await RampingCandidateAsync(Backend(alb, ecs));
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = [otherTargetState];
        ecs.RolloutState = rolloutState;

        var step = await Backend(alb, ecs).StartAsync(ramping);

        step.Status.Should().Be(WorkflowOperationStatus.Failed);
        (await CanaryWeightAsync(alb)).Should().Be(10);
    }

    [Theory]
    [InlineData("COMPLETED")]
    [InlineData("IN_PROGRESS")]
    public async Task EcsCutover_SingleServiceReplacingATask_EntersObservationInsteadOfRollingBack(string rolloutState)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var parameters = EcsParameters();
        parameters.Remove("aws.ecs.stable_service");
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest, parameters));
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];
        ecs.RolloutState = rolloutState;

        var cutover = await Backend(alb, ecs).PromoteAsync(activated);

        cutover.RollbackRecommended.Should().BeFalse();
        cutover.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [Fact]
    public async Task EcsCutover_ReplacingATaskBeforeTheTrafficShift_ReturnsToStagingWithoutRouting()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest));
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];

        var cutover = await Backend(alb, ecs).PromoteAsync(activated);

        cutover.Status.Should().Be(WorkflowOperationStatus.Submitted);
        cutover.RollbackRecommended.Should().BeFalse();
        alb.UpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task EcsCutover_ReplacingATaskAfterTheTrafficShift_EntersObservation()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest));
        await Backend(alb, ecs).PromoteAsync(activated);
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial", "draining"];

        var replay = await Backend(alb, ecs).PromoteAsync(activated);

        replay.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        replay.RollbackRecommended.Should().BeFalse();
    }

    private static async Task<WorkflowOperationRecord> ActivatedCandidateAsync(
        AwsEcsAlbDeployBackend backend, WorkflowOperationRecord operation)
    {
        var persisted = Checkpointed(operation, await backend.PrepareCheckpointAsync(operation, CancellationToken.None));
        await backend.ActivateCheckpointAsync(persisted, CancellationToken.None);
        return persisted;
    }

    private static async Task<WorkflowOperationRecord> RampingCandidateAsync(AwsEcsAlbDeployBackend backend)
    {
        var ramp = new CanaryRampSpec { StepWeights = [10, 50, 100], StepBakeDuration = TimeSpan.FromSeconds(1) };
        var operation = EcsOperation(Digest);
        var activated = await ActivatedCandidateAsync(
            backend, operation with { Deploy = operation.Deploy! with { CanaryRamp = ramp } });
        await backend.PromoteAsync(activated);
        return activated with
        {
            Status = WorkflowOperationStatus.Reconciling,
            Deploy = activated.Deploy! with
            {
                TrafficExposedAt = DateTimeOffset.UtcNow,
                CanaryRamp = ramp with { CurrentStepIndex = 1 }
            }
        };
    }

    private static async Task<int> CanaryWeightAsync(DigestAlbClient alb)
    {
        alb.RuleLookupException = null;
        var rule = await alb.GetListenerRuleWeightsAsync(ListenerRuleArn, null);
        return rule.TargetGroupWeights.Single(weight => weight.TargetGroupArn == CanaryTargetGroupArn).Weight;
    }
}
