// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class AwsEcsAlbDeployBackendTests
{
    [UnitTheory]
    [InlineData(PreviousTaskDefArn, OlderTaskDefArn)]
    [InlineData("honua-app:41", PreviousTaskDefArn)]
    public async Task RollbackAsync_StableServiceOnAnUnrecordedRevision_StillMovesTrafficOffTheCandidate(
        string recordedRevision, string stableRevision)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(stableRevision);

        var rollback = await CreateBackend(albClient, ecsClient).RollbackAsync(
            CreateOperation(currentRevision: recordedRevision, parameters: StableServiceParameters()));

        rollback.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        CanaryShare(albClient).Should().Be(0);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(1, 0)]
    [InlineData(0, 100)]
    public async Task RollbackAsync_StableServiceShortOfHealthyTargets_MovesTrafficOnlyWhenOneCanServe(
        int healthyTargets, int expectedCanaryShare)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(healthyTargets) };
        await SetCanaryShareAsync(albClient, 100);

        await CreateBackend(albClient, StableServiceRunning(PreviousTaskDefArn)).RollbackAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        CanaryShare(albClient).Should().Be(expectedCanaryShare);
    }

    [UnitTheory]
    [InlineData(PreviousTaskDefArn)]
    [InlineData("honua-app:41")]
    public async Task RollbackAsync_StableServiceStillReplacingCandidateTasks_WaitsBeforeMovingTraffic(string recordedRevision)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServicesByName[StableService] = ServiceWithRollouts(
            ("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"), ("ACTIVE", TaskDefArn, "COMPLETED"));

        await CreateBackend(albClient, ecsClient).RollbackAsync(
            CreateOperation(currentRevision: recordedRevision, parameters: StableServiceParameters()));

        CanaryShare(albClient).Should().Be(100);
    }

    [UnitTest]
    public async Task Rollback_StableServiceOneTaskShort_MovesTrafficAndReachesTheCompletionDecision()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(1) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServicesByName[StableService] = ServiceWithRollouts(("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"));
        var backend = CreateBackend(albClient, ecsClient);
        var operation = CreateOperation(
            status: WorkflowOperationStatus.RollbackRequested, currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters());

        await backend.RollbackAsync(operation);
        var observation = await backend.ObserveAsync(operation);

        CanaryShare(albClient).Should().Be(0);
        observation.Message.Should().NotContain("still rolling back");
    }

    [UnitTheory]
    [InlineData(PreviousTaskDefArn)]
    [InlineData("honua-app:41")]
    public async Task CompleteProtectionAsync_StableServiceOnAnUnrecordedRevision_FailsWithTheReason(string recordedRevision)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(OlderTaskDefArn);

        var handoff = await CreateBackend(albClient, ecsClient).CompleteProtectionAsync(
            CreateOperation(currentRevision: recordedRevision, parameters: StableServiceParameters()));

        handoff.Status.Should().Be(WorkflowOperationStatus.Failed);
        handoff.Message.Should().Contain("no longer runs the revision recorded");
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
        CanaryShare(albClient).Should().Be(100);
    }
}
