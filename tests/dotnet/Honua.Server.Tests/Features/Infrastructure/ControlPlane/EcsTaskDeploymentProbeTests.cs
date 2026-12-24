// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class EcsTaskDeploymentProbeTests
{
    private const string TaskArn = "arn:aws-us-gov:ecs:us-gov-west-1:123456789012:task/main/0f";
    private const string ClusterArn = "arn:aws-us-gov:ecs:us-gov-west-1:123456789012:cluster/main";

    [UnitTheory]
    [InlineData("ecs-svc/own", "IN_PROGRESS", 1, TaskDeploymentState.Current)]
    [InlineData("ecs-svc/new", "IN_PROGRESS", 0, TaskDeploymentState.Current)]
    [InlineData("ecs-svc/new", "FAILED", 1, TaskDeploymentState.Current)]
    [InlineData("ecs-svc/new", "IN_PROGRESS", 1, TaskDeploymentState.Superseded)]
    [InlineData("ecs-svc/new", "COMPLETED", 2, TaskDeploymentState.Superseded)]
    public async Task ReadAsync_ComparesTheTasksDeploymentWithThePrimary(
        string primary, string rollout, int running, object expected)
    {
        var ecs = Ecs(new AwsEcsDeploymentState
        {
            DeploymentId = primary,
            Status = "PRIMARY",
            RolloutState = rollout,
            RunningCount = running
        }, new AwsEcsDeploymentState { DeploymentId = "ecs-svc/own", Status = "ACTIVE", RunningCount = 1 });

        var state = await Probe(ecs, "honua").ReadAsync(CancellationToken.None);

        Assert.Equal(expected, state);
    }

    [UnitTest]
    public async Task ReadAsync_NoServiceOrNoDeploymentListed_IsUnknown()
    {
        Assert.Equal(TaskDeploymentState.Unknown, await Probe(Ecs(), serviceName: null).ReadAsync(CancellationToken.None));
        Assert.Equal(TaskDeploymentState.Unknown, await Probe(Ecs(), "honua").ReadAsync(CancellationToken.None));
    }

    [UnitTheory]
    [InlineData("main")]
    [InlineData(ClusterArn)]
    public void From_ClusterByNameOrArn_GivesTheServiceArn(string cluster)
    {
        using var metadata = JsonDocument.Parse(
            $$"""{"Cluster":"{{cluster}}","TaskARN":"{{TaskArn}}","ServiceName":"honua"}""");

        var address = EcsTaskAddress.From(metadata.RootElement);

        Assert.Equal(new EcsTaskAddress(ClusterArn, TaskArn, "honua"), address);
        Assert.Equal("arn:aws-us-gov:ecs:us-gov-west-1:123456789012:service/main/honua", address!.ServiceArn);
        Assert.Equal("us-gov-west-1", address.Region);
    }

    [UnitTest]
    public void From_TaskWithoutAService_HasNoServiceArn()
    {
        using var metadata = JsonDocument.Parse($$"""{"Cluster":"main","TaskARN":"{{TaskArn}}"}""");

        Assert.Null(EcsTaskAddress.From(metadata.RootElement)!.ServiceArn);
    }

    private static EcsTaskDeploymentProbe Probe(IAwsEcsClient ecs, string? serviceName)
    {
        var task = Substitute.For<IEcsServingTask>();
        task.GetAddressAsync(Arg.Any<CancellationToken>()).Returns(new EcsTaskAddress(ClusterArn, TaskArn, serviceName));
        return new EcsTaskDeploymentProbe(task, ecs);
    }

    private static IAwsEcsClient Ecs(params AwsEcsDeploymentState[] deployments)
    {
        var ecs = Substitute.For<IAwsEcsClient>();
        ecs.DescribeTaskDeploymentAsync(ClusterArn, TaskArn, "us-gov-west-1", Arg.Any<CancellationToken>())
            .Returns("ecs-svc/own");
        ecs.DescribeServiceAsync(ClusterArn, "honua", "us-gov-west-1", Arg.Any<CancellationToken>())
            .Returns(new AwsEcsServiceState { ServiceName = "honua", Status = "ACTIVE", Deployments = [.. deployments] });
        return ecs;
    }
}
