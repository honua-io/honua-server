// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ReleaseImageConvergenceTests
{
    [Fact]
    public async Task EcsCutover_SingleServiceCandidateWithFiringAlarm_EntersObservation()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var parameters = EcsParameters();
        parameters.Remove("aws.ecs.stable_service");
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest, parameters));

        var cutover = await AlarmedBackend(alb, ecs).PromoteAsync(activated);

        cutover.Status.Should().Be(WorkflowOperationStatus.Reconciling,
            "the candidate already serves all traffic, so it has to be observed");
    }

    [Fact]
    public async Task EcsCutover_ShiftedTrafficWithFiringAlarm_EntersObservation()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest));
        await Backend(alb, ecs).PromoteAsync(activated);

        var replay = await AlarmedBackend(alb, ecs).PromoteAsync(activated);

        replay.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        alb.UpdateCount.Should().Be(1);
    }

    [Fact]
    public async Task EcsCutover_FiringAlarmBeforeTheTrafficShift_RefusesWithoutRouting()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest));

        var act = () => AlarmedBackend(alb, ecs).PromoteAsync(activated);

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        alb.UpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task EcsActivation_ServiceAlreadyRunsTheCandidateWithFiringAlarm_MovesOnToObservation()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var activated = await ActivatedCandidateAsync(Backend(alb, ecs), EcsOperation(Digest));

        var replay = await AlarmedBackend(alb, ecs).ActivateCheckpointAsync(activated, CancellationToken.None);

        replay.Status.Should().Be(WorkflowOperationStatus.Submitted);
        ecs.Calls.Count(call => call == "update-service").Should().Be(1);
    }

    [Fact]
    public async Task EcsActivation_FiringAlarmBeforeTheServiceUpdate_Refuses()
    {
        var alb = new DigestAlbClient();
        var ecs = new DigestEcsClient();
        var operation = EcsOperation(Digest);
        var prepared = Checkpointed(operation, await Backend(alb, ecs).PrepareCheckpointAsync(operation, CancellationToken.None));

        var act = () => AlarmedBackend(alb, ecs).ActivateCheckpointAsync(prepared, CancellationToken.None);

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        ecs.Calls.Should().NotContain("update-service");
    }

    private static AwsEcsAlbDeployBackend AlarmedBackend(DigestAlbClient alb, DigestEcsClient ecs)
    {
        var admission = Substitute.For<IAwsDeploymentAlarmAdmission>();
        admission.GetBlockingReasonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("A deployment alarm is firing."));
        return new AwsEcsAlbDeployBackend(
            new AwsEcsAlbDeployClients(alb, ecs), NullLogger<AwsEcsAlbDeployBackend>.Instance, admission);
    }
}
