// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class AwsEcsAlbDeployBackendTests
{
    [UnitTheory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 0)]
    public async Task StartAsync_CanaryWithoutLastingTasks_HoldsTrafficOnStable(int running, int pending, int desired)
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 25);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ServiceWithTasks(PreviousTaskDefArn, (running, pending, desired));

        var submission = await CreateBackend(albClient, ecsClient).StartAsync(CanaryDeployWithStableService());

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTheory]
    [InlineData(0, 0)]
    [InlineData(0, 2)]
    [InlineData(25, 0)]
    public async Task ResumeSubmissionAsync_InterruptedBeforeFirstTraffic_KeepsTrafficOnStable(int canaryShare, int running)
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, canaryShare);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ServiceWithTasks(PreviousTaskDefArn, (running, 0, 2));

        var resumed = await CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CanaryDeployWithStableService(), CancellationToken.None);

        resumed.Status.Should().Be(WorkflowOperationStatus.Submitted);
        resumed.Message.Should().Contain("traffic held on stable");
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ObserveAsync_ResumedCandidateBecomesHealthyAfterRestart_ReceivesItsFirstTraffic()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ServiceWithTasks(PreviousTaskDefArn, (0, 0, 2));
        await CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(CanaryDeployWithStableService(), CancellationToken.None);

        ecsClient.ServiceState = ConvergedServiceState(TaskDefArn);
        albClient.TargetHealth = HealthyTargets(2);
        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(CanaryDeployWithStableService());

        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        CanaryShare(albClient).Should().Be(10);
    }

    [UnitTheory]
    [InlineData(WorkflowOperationStatus.Submitted)]
    [InlineData(WorkflowOperationStatus.Reconciling)]
    public async Task ObserveAsync_ExposedCandidateReturnedToZeroTraffic_IsNeverRoutedAgain(WorkflowOperationStatus status)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(TaskDefArn);

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(ExposedCanaryDeploy(status));

        observation.RollbackRecommended.Should().BeFalse();
        observation.PromotionRecommended.Should().BeFalse();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ObserveAsync_ExposedCandidateStaysAtZeroTrafficPastLimit_RecommendsRollback()
    {
        var parameters = StableServiceParameters(CanaryParameters());
        parameters[AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O", CultureInfo.InvariantCulture);
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(TaskDefArn);

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(
            ExposedCanaryDeploy(WorkflowOperationStatus.Reconciling, parameters));

        observation.RollbackRecommended.Should().BeTrue();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ObserveAsync_CanaryScaledToZero_WaitsWithoutTrafficAndAsksForScaleUp()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = new AwsAlbTargetHealthState() };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ServiceWithTasks(TaskDefArn, (0, 0, 0));

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(CanaryDeployWithStableService());

        observation.Status.Should().Be(WorkflowOperationStatus.Submitted);
        observation.Message.Should().Contain("scale it up");
        observation.UpdatedDeployParameters.Should().ContainKey(AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey);
        CanaryShare(albClient).Should().Be(0);
    }

    private static AwsEcsServiceState ServiceWithTasks(string taskDefinitionArn, (int Running, int Pending, int Desired) tasks)
        => ConvergedServiceState(taskDefinitionArn) with
        {
            RunningCount = tasks.Running,
            PendingCount = tasks.Pending,
            DesiredCount = tasks.Desired
        };

    private static WorkflowOperationRecord CanaryDeployWithStableService(
        WorkflowOperationStatus status = WorkflowOperationStatus.Submitted, Dictionary<string, string>? parameters = null)
        => CreateOperation(
            currentRevision: PreviousTaskDefArn,
            status: status,
            parameters: parameters ?? StableServiceParameters(CanaryParameters()));

    private static WorkflowOperationRecord ExposedCanaryDeploy(
        WorkflowOperationStatus status, Dictionary<string, string>? parameters = null)
    {
        var operation = CanaryDeployWithStableService(status, parameters);
        return operation with
        {
            Deploy = operation.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-5) }
        };
    }
}
