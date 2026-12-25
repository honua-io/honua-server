// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.Runtime;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class AwsEcsAlbDeployBackendTests
{
    private const string OlderTaskDefArn = "arn:aws:ecs:us-east-1:123456789012:task-definition/honua-app:40";

    public static TheoryData<Exception> ConnectionFailures => new()
    {
        new IOException("Connection reset by peer"),
        new TimeoutException("The operation has timed out."),
        new TaskCanceledException("The request was canceled.", new TimeoutException("HttpClient.Timeout elapsed.")),
        new AmazonServiceException("Request failed.", new HttpRequestException("Connection refused"))
    };

    [UnitTheory]
    [MemberData(nameof(ConnectionFailures))]
    public async Task ObserveAsync_ConnectionFailure_IsDeferredUnderTheRetryLimit(Exception failure)
    {
        var backend = CreateBackend(ecsClient: new StubAwsEcsClient { DescribeException = failure });

        var act = () => backend.ObserveAsync(CreateOperation(status: WorkflowOperationStatus.Reconciling));

        await act.Should().ThrowAsync<DeployProviderTransientException>();
    }

    [UnitTest]
    public async Task ObserveAsync_CallerCancellation_Propagates()
    {
        var backend = CreateBackend(ecsClient: new StubAwsEcsClient { DescribeException = new TaskCanceledException() });

        var act = () => backend.ObserveAsync(CreateOperation());

        await act.Should().ThrowAsync<TaskCanceledException>();
    }

    [UnitTest]
    public async Task ObserveAsync_FailedTaskDefinitionRollout_RecommendsRollback()
    {
        var ecsClient = new StubAwsEcsClient { ServiceState = ServiceWithRollouts(("PRIMARY", TaskDefArn, "FAILED")) };

        var observation = await CreateBackend(ecsClient: ecsClient).ObserveAsync(CreateOperation(currentRevision: PreviousTaskDefArn));

        observation.RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task ObserveAsync_RolloutRevertedByTheProvider_RecommendsRollback()
    {
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ServiceWithRollouts(("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"), ("ACTIVE", TaskDefArn, "FAILED"))
        };

        var observation = await CreateBackend(ecsClient: ecsClient).ObserveAsync(CreateOperation(currentRevision: PreviousTaskDefArn));

        observation.RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task ObserveAsync_FailedRolloutOfAnotherRevision_KeepsReconciling()
    {
        var ecsClient = new StubAwsEcsClient { ServiceState = ServiceWithRollouts(("PRIMARY", PreviousTaskDefArn, "FAILED")) };

        var observation = await CreateBackend(ecsClient: ecsClient).ObserveAsync(CreateOperation(currentRevision: OlderTaskDefArn));

        observation.RollbackRecommended.Should().BeFalse();
        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public async Task CompleteProtectionAsync_TaskDefinitionDeploy_MovesTheStableServiceThenReturnsTraffic()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        var backend = CreateBackend(albClient, ecsClient);
        var operation = CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters());

        var handoff = await backend.CompleteProtectionAsync(operation);

        handoff.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        ecsClient.LastUpdatedService.Should().Be(StableService);
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(100, "the canary serves until the stable service is healthy");

        ecsClient.ServicesByName[StableService] = ConvergedServiceState(TaskDefArn);
        var completed = await backend.CompleteProtectionAsync(operation);

        completed.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task CompleteProtectionAsync_StableRolloutRevertedByTheProvider_FailsWithoutRepeatingIt()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServicesByName[StableService] = ServiceWithRollouts(
            ("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"), ("ACTIVE", TaskDefArn, "FAILED"));

        var handoff = await CreateBackend(albClient, ecsClient).CompleteProtectionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        handoff.Status.Should().Be(WorkflowOperationStatus.Failed);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
        CanaryShare(albClient).Should().Be(100);
    }

    [UnitTheory]
    [InlineData(PreviousTaskDefArn)]
    [InlineData(TaskDefArn)]
    public async Task PrepareSubmissionAsync_StableServiceBehindTheServingRevision_RefusesWithoutAnyChange(string servingRevision)
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(OlderTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(servingRevision);

        var prepared = await CreateBackend(albClient, ecsClient).PrepareSubmissionAsync(
            CreateOperation(parameters: StableServiceParameters(CanaryParameters())), CancellationToken.None);

        prepared.Status.Should().Be(WorkflowOperationStatus.Failed);
        prepared.Message.Should().Be(AwsEcsAlbDeployBackend.StableServiceBehindMessage);
        CanaryShare(albClient).Should().Be(100);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTest]
    public async Task PrepareSubmissionAsync_StableServiceStillRollingToTheServingRevision_Refuses()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(PreviousTaskDefArn);
        ecsClient.ServicesByName[StableService] = ServiceWithRollouts(("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"));

        var prepared = await CreateBackend(albClient, ecsClient).PrepareSubmissionAsync(
            CreateOperation(parameters: StableServiceParameters(CanaryParameters())), CancellationToken.None);

        prepared.Status.Should().Be(WorkflowOperationStatus.Failed);
    }

    [UnitTest]
    public async Task PrepareSubmissionAsync_IdleCanaryLeftOnAnotherRevision_ReportsTheStableRevision()
    {
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(OlderTaskDefArn);

        var prepared = await CreateBackend(ecsClient: ecsClient).PrepareSubmissionAsync(
            CreateOperation(parameters: StableServiceParameters(CanaryParameters())), CancellationToken.None);

        prepared.Status.Should().Be(WorkflowOperationStatus.Submitted);
        prepared.ObservedRevision.Should().Be(PreviousTaskDefArn);
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_TrafficShiftedButServiceNotUpdated_UpdatesTheServiceAndKeepsThePriorRevision()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(PreviousTaskDefArn) };

        var resumed = await CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()), CancellationToken.None);

        resumed.Status.Should().Be(WorkflowOperationStatus.Submitted);
        resumed.ObservedRevision.Should().Be(PreviousTaskDefArn);
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(10);
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_CanaryCarriesMoreThanTheTargetShare_LowersTheShareBeforeTheServiceUpdate()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ConvergedServiceState(PreviousTaskDefArn),
            UpdateException = new IOException("Connection reset by peer")
        };

        var act = () => CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()), CancellationToken.None);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        CanaryShare(albClient).Should().Be(10);
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_ServiceUpdateFails_LeavesTrafficWhereItWas()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ConvergedServiceState(OlderTaskDefArn),
            UpdateException = new IOException("Connection reset by peer")
        };

        var act = () => CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn), CancellationToken.None);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_RolloutAlreadyFailed_LeavesTheRollbackToObservation()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ServiceWithRollouts(("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"), ("ACTIVE", TaskDefArn, "FAILED"))
        };

        var resumed = await CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn), CancellationToken.None);

        resumed.Status.Should().Be(WorkflowOperationStatus.Submitted);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_EveryChangeAlreadyMadeWithFiringAlarm_MovesOnToObservation()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };

        var resumed = await CreateAlarmedBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()), CancellationToken.None);

        resumed.Status.Should().Be(WorkflowOperationStatus.Submitted);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_FiringAlarmBeforeTheServiceUpdate_ReturnsTheShareToStableAndHolds()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 10);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServiceState = ConvergedServiceState(OlderTaskDefArn);
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters(CanaryParameters()));

        var act = () => CreateAlarmedBackend(albClient, ecsClient).ResumeSubmissionAsync(operation, CancellationToken.None);

        await act.Should().ThrowAsync<DeployAdmissionBlockedException>();
        CanaryShare(albClient).Should().Be(0);
        ecsClient.LastUpdateTaskDefinitionArn.Should().BeNull();
    }

    [UnitTest]
    public async Task ResumeSubmissionAsync_ConnectionFailure_IsDeferredWithoutChangingTraffic()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = new StubAwsEcsClient { DescribeException = new IOException("Connection reset by peer") };

        var act = () => CreateBackend(albClient, ecsClient).ResumeSubmissionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn), CancellationToken.None);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        CanaryShare(albClient).Should().Be(100);
    }

    [UnitTest]
    public async Task RollbackAsync_StableServiceAlreadyOnTheCandidate_RestoresItBeforeReturningTraffic()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(TaskDefArn);

        var rollback = await CreateBackend(albClient, ecsClient).RollbackAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        rollback.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        ecsClient.LastUpdatedService.Should().Be(StableService);
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(PreviousTaskDefArn);
        CanaryShare(albClient).Should().Be(100);
    }

    [UnitTheory]
    [InlineData(TaskDefArn)]
    [InlineData(OlderTaskDefArn)]
    public async Task ObserveAsync_RollbackWhileTheStableServiceReplacesTasks_WaitsForTheStableRollout(string replacedRevision)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        ecsClient.ServicesByName[StableService] = ServiceWithRollouts(
            ("PRIMARY", PreviousTaskDefArn, "IN_PROGRESS"), ("ACTIVE", replacedRevision, "COMPLETED"));

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(CreateOperation(
            status: WorkflowOperationStatus.RollbackRequested,
            currentRevision: PreviousTaskDefArn,
            parameters: StableServiceParameters()));

        observation.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        observation.Message.Should().Contain("still rolling back");
    }

    private static AwsEcsAlbDeployBackend CreateAlarmedBackend(StubAwsAlbClient albClient, StubAwsEcsClient ecsClient)
    {
        var admission = Substitute.For<IAwsDeploymentAlarmAdmission>();
        admission.GetBlockingReasonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("A deployment alarm is firing."));
        return new AwsEcsAlbDeployBackend(
            new AwsEcsAlbDeployClients(albClient, ecsClient), NullLogger<AwsEcsAlbDeployBackend>.Instance, admission);
    }

    private static StubAwsEcsClient StableServiceRunning(string taskDefinitionArn)
    {
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        ecsClient.ServicesByName[StableService] = ConvergedServiceState(taskDefinitionArn);
        return ecsClient;
    }

    private static Dictionary<string, string> StableServiceParameters(Dictionary<string, string>? parameters = null)
        => new(parameters ?? BaseParameters(), StringComparer.Ordinal) { ["aws.ecs.stable_service"] = StableService };

    private static AwsEcsServiceState ServiceWithRollouts(params (string Status, string TaskDefinition, string RolloutState)[] rollouts)
        => ConvergedServiceState(rollouts[0].TaskDefinition) with
        {
            Deployments = rollouts.Select(rollout => new AwsEcsDeploymentState
            {
                DeploymentId = rollout.TaskDefinition,
                Status = rollout.Status,
                TaskDefinitionArn = rollout.TaskDefinition,
                RolloutState = rollout.RolloutState,
                RunningCount = 2,
                DesiredCount = 2
            }).ToArray()
        };

    private static AwsAlbTargetHealthState HealthyTargets(int count)
        => new()
        {
            Targets = Enumerable.Range(0, count)
                .Select(index => new AwsAlbTargetHealth { TargetId = $"target-{index}", State = "healthy" })
                .ToArray()
        };

    private static Task<AwsAlbListenerRuleState> SetCanaryShareAsync(StubAwsAlbClient albClient, int share)
        => SetWeightsAsync(albClient, share, 100 - share);

    private static Task<AwsAlbListenerRuleState> SetWeightsAsync(StubAwsAlbClient albClient, int canaryWeight, int stableWeight)
        => albClient.UpdateListenerRuleWeightsAsync(
            ListenerRuleArn,
            [
                new AwsAlbTargetGroupWeight { TargetGroupArn = CanaryTargetGroupArn, Weight = canaryWeight },
                new AwsAlbTargetGroupWeight { TargetGroupArn = StableTargetGroupArn, Weight = stableWeight }
            ],
            "us-east-1");

    private static int CanaryShare(StubAwsAlbClient albClient)
        => albClient.RuleState.TargetGroupWeights.Single(weight => weight.TargetGroupArn == CanaryTargetGroupArn).Weight;
}
