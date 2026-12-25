// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class AwsEcsAlbDeployBackendTests
{
    [UnitTest]
    public async Task StartAsync_TransientEcsUpdateError_RestoresWeightsAndDefersForRetry()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ConvergedServiceState(PreviousTaskDefArn),
            UpdateException = ThrottledElbError()
        };
        var backend = CreateBackend(albClient, ecsClient);

        var act = () => backend.StartAsync(CreateOperation(currentRevision: PreviousTaskDefArn, parameters: CanaryParameters()));

        await act.Should().ThrowAsync<DeployProviderTransientException>();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ObserveAsync_ThrottledServiceLookup_DefersUnderTheRetryLimit()
    {
        var ecsClient = new StubAwsEcsClient { DescribeException = ThrottledElbError() };
        var backend = CreateBackend(ecsClient: ecsClient);

        var act = () => backend.ObserveAsync(CreateOperation(
            currentRevision: PreviousTaskDefArn,
            status: WorkflowOperationStatus.Reconciling));

        await act.Should().ThrowAsync<DeployProviderTransientException>();
    }

    [UnitTest]
    public async Task CompleteProtectionAsync_MissingCurrentRevisionWithStableOnCandidate_ReturnsTrafficToStable()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 100);
        var ecsClient = StableServiceRunning(TaskDefArn);
        var backend = CreateBackend(albClient, ecsClient);

        var completed = await backend.CompleteProtectionAsync(
            CreateOperation(currentRevision: null, parameters: StableServiceParameters()));

        completed.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task CompleteProtectionAsync_TrafficAlreadyReturnedToStable_RecommendsVerifiedRollback()
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = StableServiceRunning(PreviousTaskDefArn);
        var backend = CreateBackend(albClient, ecsClient);

        var outcome = await backend.CompleteProtectionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        outcome.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        outcome.RollbackRecommended.Should().BeTrue();
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(999)]
    public async Task CompleteProtectionAsync_TrafficReturnedByHandWithAnyStableWeight_RecommendsVerifiedRollback(int stableWeight)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetWeightsAsync(albClient, canaryWeight: 0, stableWeight);
        var backend = CreateBackend(albClient, StableServiceRunning(PreviousTaskDefArn));

        var outcome = await backend.CompleteProtectionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        outcome.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        outcome.RollbackRecommended.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public async Task CompleteProtectionAsync_TrafficNotReturnedToStable_IsRefused(int canaryWeight, int stableWeight)
    {
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetWeightsAsync(albClient, canaryWeight, stableWeight);
        var backend = CreateBackend(albClient, StableServiceRunning(PreviousTaskDefArn));

        var act = () => backend.CompleteProtectionAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters()));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*must serve traffic*");
    }

    [UnitTest]
    public async Task StartAsync_TaskDefinitionDeployStartingFromZeroTasks_LeavesTrafficOnStableUntilHealthy()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = new AwsEcsServiceState
            {
                ServiceName = CanaryService,
                TaskDefinitionArn = PreviousTaskDefArn,
                RunningCount = 0,
                PendingCount = 0,
                DesiredCount = 1,
                Status = "ACTIVE"
            }
        };
        ecsClient.ServicesByName[StableService] = ConvergedServiceState(PreviousTaskDefArn);

        var submission = await CreateBackend(albClient, ecsClient).StartAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters(CanaryParameters())));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task StartAsync_TaskDefinitionDeployStartingFromZeroTasks_ResetsLeftoverCanaryWeightToZero()
    {
        var albClient = new StubAwsAlbClient();
        await SetCanaryShareAsync(albClient, 25);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = new AwsEcsServiceState
            {
                ServiceName = CanaryService,
                TaskDefinitionArn = PreviousTaskDefArn,
                RunningCount = 0,
                PendingCount = 0,
                DesiredCount = 1,
                Status = "ACTIVE"
            }
        };
        ecsClient.ServicesByName[StableService] = ConvergedServiceState(PreviousTaskDefArn);

        var submission = await CreateBackend(albClient, ecsClient).StartAsync(
            CreateOperation(currentRevision: PreviousTaskDefArn, parameters: StableServiceParameters(CanaryParameters())));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        submission.Message.Should().Contain("traffic held on stable");
        ecsClient.LastUpdateTaskDefinitionArn.Should().Be(TaskDefArn);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task ObserveAsync_ZeroTaskCandidateWithZeroTraffic_WaitsBeyondReplacementGracePeriod()
    {
        var parameters = StableServiceParameters(CanaryParameters());
        parameters[AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture);
        parameters[AwsEcsAlbDeployBackend.TargetReplacementStartedAtParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-4).ToString("O", CultureInfo.InvariantCulture);
        var albClient = new StubAwsAlbClient { TargetHealth = new AwsAlbTargetHealthState() };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient
        {
            ServiceState = ServiceWithRollouts(("PRIMARY", TaskDefArn, "IN_PROGRESS"))
        };
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn,
            parameters: parameters,
            status: WorkflowOperationStatus.Reconciling);
        operation = operation with
        {
            Deploy = operation.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-5) }
        };

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(operation);

        observation.RollbackRecommended.Should().BeFalse();
        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public async Task ObserveAsync_ZeroTaskCandidateWithUnhealthyTargetsPastLimit_RecommendsRollback()
    {
        var parameters = StableServiceParameters(CanaryParameters());
        parameters[AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O", CultureInfo.InvariantCulture);
        var albClient = new StubAwsAlbClient { TargetHealth = OneUnhealthyTarget() };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn,
            parameters: parameters,
            status: WorkflowOperationStatus.Submitted);

        var observation = await CreateBackend(albClient, ecsClient).ObserveAsync(operation);

        observation.RollbackRecommended.Should().BeTrue();
        observation.Status.Should().Be(WorkflowOperationStatus.Submitted);
    }

    [UnitTest]
    public async Task ObserveAsync_ZeroTaskCandidateHealthyButAlarmBlockedPastLimit_RecommendsRollback()
    {
        var parameters = StableServiceParameters(CanaryParameters());
        parameters[AwsEcsAlbDeployBackend.ServiceUnsettledSinceParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O", CultureInfo.InvariantCulture);
        var albClient = new StubAwsAlbClient { TargetHealth = HealthyTargets(2) };
        await SetCanaryShareAsync(albClient, 0);
        var ecsClient = new StubAwsEcsClient { ServiceState = ConvergedServiceState(TaskDefArn) };
        var admission = Substitute.For<IAwsDeploymentAlarmAdmission>();
        admission.GetBlockingReasonAsync("prod-ecs", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("Deployment alarm admission is blocked."));
        var backend = new AwsEcsAlbDeployBackend(
            new AwsEcsAlbDeployClients(albClient, ecsClient),
            NullLogger<AwsEcsAlbDeployBackend>.Instance,
            alarmAdmission: admission);
        var operation = CreateOperation(
            currentRevision: PreviousTaskDefArn,
            parameters: parameters,
            status: WorkflowOperationStatus.Submitted);

        var observation = await backend.ObserveAsync(operation);

        observation.RollbackRecommended.Should().BeTrue();
        observation.Status.Should().Be(WorkflowOperationStatus.Submitted);
        CanaryShare(albClient).Should().Be(0);
    }

    [UnitTest]
    public async Task StartAsync_TransientEcsErrorOnNonArnNonDigestRevision_ReturnsSanitizedFailureInsteadOfDeferring()
    {
        var ecsClient = new StubAwsEcsClient { DescribeException = ThrottledElbError() };
        var backend = CreateBackend(ecsClient: ecsClient);

        var submission = await backend.StartAsync(CreateOperation(
            desiredRevision: "honua-api:floating",
            currentRevision: PreviousTaskDefArn,
            parameters: CanaryParameters()));

        submission.Status.Should().Be(WorkflowOperationStatus.Failed);
    }
}
