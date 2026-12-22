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
    [InlineData("honua-server:41", PreviousTaskDefArn)]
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
}
