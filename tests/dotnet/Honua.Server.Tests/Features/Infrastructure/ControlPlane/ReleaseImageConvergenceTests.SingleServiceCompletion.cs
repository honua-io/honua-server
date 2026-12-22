// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ReleaseImageConvergenceTests
{
    [Theory]
    [InlineData(1, WorkflowOperationStatus.Reconciling)]
    [InlineData(31, WorkflowOperationStatus.Failed)]
    public async Task EcsProtection_SingleServiceShortOfTargets_MeasuresTheWaitFromTheWindowEnd(
        int minutesSinceWindowEnd, WorkflowOperationStatus expected)
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient { DeploymentCreatedAt = DateTimeOffset.UtcNow.AddHours(-2) };
        var exposed = await ExposedCandidateAsync(Backend(alb, ecs), EcsServiceLayout.SingleService);
        var windowEnded = exposed with
        {
            Deploy = exposed.Deploy! with
            {
                Protection = new DeployProtectionState
                {
                    PreviousRevision = CurrentTaskDef,
                    CandidateRevision = Digest,
                    FirstExposureAt = DateTimeOffset.UtcNow.AddHours(-2),
                    ObservationDeadline = DateTimeOffset.UtcNow.AddMinutes(-minutesSinceWindowEnd),
                    PolicyDigest = "policy"
                }
            }
        };
        alb.HealthyTargets = 1;
        alb.OtherTargetStates = ["initial"];

        var completion = await Backend(alb, ecs).CompleteProtectionAsync(windowEnded);

        completion.Status.Should().Be(expected);
    }
}
