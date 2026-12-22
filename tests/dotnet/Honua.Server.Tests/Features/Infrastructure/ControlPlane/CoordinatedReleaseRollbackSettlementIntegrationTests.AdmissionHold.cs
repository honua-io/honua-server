// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class CoordinatedReleaseRollbackSettlementIntegrationTests
{
    [UnitTest]
    public async Task Reconcile_ContainerPlanBlocked_FailsTheStepWithTheReasonInsteadOfWaiting()
    {
        await AssertBlockedContainerPlanFailsTheStepAsync(new LocalDeployTargetRegistry());
    }

    [UnitTest]
    public async Task Reconcile_ContainerPlanBlockedOnApprovalTarget_FailsTheStepWithTheReasonInsteadOfWaiting()
    {
        await AssertBlockedContainerPlanFailsTheStepAsync(new LocalDeployTargetRegistry { TargetRequiresApproval = true });
    }

    private static async Task AssertBlockedContainerPlanFailsTheStepAsync(LocalDeployTargetRegistry registry)
    {
        const string blockingReason = "Deployment alarm is firing.";
        var store = new InMemoryWorkflowOperationStore();
        var provider = new ReplicaPairProvider(ReplicaAddress(GetFreePort()), ReplicaAddress(GetFreePort()));
        var backend = new ReplicaPairDeployBackend(provider) { PlanBlockingReason = blockingReason };
        var reconciler = CreateProductionReconciler(
            new ProductionReconcilerSetup(store, backend, new FaultingMetadataStep()) { Registry = registry });
        var operation = await CreateCoordinatedOperationAsync(store, priorRevisionAvailable: true);

        WorkflowOperationRecord? unwinding = null;
        for (var cycle = 0; cycle < 10 && unwinding is null; cycle++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
            var current = (await store.GetAsync(operation.OperationId))!;
            if (current.Status == WorkflowOperationStatus.AwaitingApproval)
            {
                await CoordinatedGateTestApproval.ApproveAsync(store, current);
            }
            else if (current.Status == WorkflowOperationStatus.RollbackRequested)
            {
                unwinding = current;
            }
        }

        unwinding.Should().NotBeNull("a container plan that cannot be submitted must not hold the release open");
        unwinding!.ErrorMessage.Should().Contain(blockingReason);
        unwinding.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.Failed);
        provider.CandidateStarts.Should().Be(0);
    }

    [UnitTest]
    public async Task Reconcile_ContainerHeldByFiringAlarm_SubmitsTheRolloutOnceTheAlarmClears()
    {
        const string alarmReason = "Deployment alarm is firing.";
        var store = new InMemoryWorkflowOperationStore();
        var provider = new ReplicaPairProvider(ReplicaAddress(GetFreePort()), ReplicaAddress(GetFreePort()));
        var backend = new ReplicaPairDeployBackend(provider) { AdmissionAlarmReason = alarmReason };
        var reconciler = CreateProductionReconciler(store, backend, new FaultingMetadataStep());
        var operation = await CreateCoordinatedOperationAsync(store, priorRevisionAvailable: true);

        var held = await DriveUntilContainerChildCreatedAsync(store, reconciler, operation.OperationId);
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        var child = (await store.GetAsync(held.CoordinatedRelease!.ContainerOperationId!))!;
        child.Status.Should().Be(WorkflowOperationStatus.Planned);
        held.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Detail
            .Should().Contain(alarmReason);
        provider.CandidateStarts.Should().Be(0);

        backend.AdmissionAlarmReason = null;
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        provider.CandidateStarts.Should().Be(1, "the held rollout is submitted again once admission allows it");
        (await store.GetAsync(child.OperationId))!.Status.Should().NotBe(WorkflowOperationStatus.Planned);
    }

    [UnitTest]
    public async Task Reconcile_ContainerHeldPastTheAdmissionLimit_FailsTheStepWithTheAlarmReason()
    {
        const string alarmReason = "Deployment alarm is firing.";
        var store = new InMemoryWorkflowOperationStore();
        var provider = new ReplicaPairProvider(ReplicaAddress(GetFreePort()), ReplicaAddress(GetFreePort()));
        var backend = new ReplicaPairDeployBackend(provider) { AdmissionAlarmReason = alarmReason };
        var reconciler = CreateProductionReconciler(
            new ProductionReconcilerSetup(store, backend, new FaultingMetadataStep()) { AdmissionHoldLimit = TimeSpan.Zero });
        var operation = await CreateCoordinatedOperationAsync(store, priorRevisionAvailable: true);

        await DriveUntilContainerChildCreatedAsync(store, reconciler, operation.OperationId);
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        var unwinding = (await store.GetAsync(operation.OperationId))!;
        unwinding.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        unwinding.ErrorMessage.Should().Contain(alarmReason);
        unwinding.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.Failed);
        provider.CandidateStarts.Should().Be(0);
    }

    [UnitTest]
    public async Task Reconcile_ContainerHeldPastTheAdmissionLimit_SettlesTheReleaseAsRolledBack()
    {
        var store = new InMemoryWorkflowOperationStore();
        var provider = new ReplicaPairProvider(ReplicaAddress(GetFreePort()), ReplicaAddress(GetFreePort()));
        var backend = new ReplicaPairDeployBackend(provider) { AdmissionAlarmReason = "Deployment alarm is firing." };
        var reconciler = CreateProductionReconciler(
            new ProductionReconcilerSetup(store, backend, new FaultingMetadataStep()) { AdmissionHoldLimit = TimeSpan.Zero });
        var operation = await CreateCoordinatedOperationAsync(store, priorRevisionAvailable: true);
        await DriveUntilContainerChildCreatedAsync(store, reconciler, operation.OperationId);

        for (var cycle = 0; cycle < 5; cycle++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
        }

        var settled = (await store.GetAsync(operation.OperationId))!;
        settled.Status.Should().Be(WorkflowOperationStatus.RolledBack, "the container rollout never reached the provider");
        settled.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.RolledBack);
        provider.CandidateStarts.Should().Be(0);
    }

    [UnitTest]
    public async Task Reconcile_HeldContainerRetryFindsAdmissionBusy_KeepsTheReleaseWaiting()
    {
        const string alarmReason = "Deployment alarm is firing.";
        var store = new InMemoryWorkflowOperationStore();
        var provider = new ReplicaPairProvider(ReplicaAddress(GetFreePort()), ReplicaAddress(GetFreePort()));
        var backend = new ReplicaPairDeployBackend(provider) { AdmissionAlarmReason = alarmReason };
        var reconciler = CreateProductionReconciler(
            new ProductionReconcilerSetup(store, backend, new FaultingMetadataStep())
            {
                RestoreCell = new RestoreCellOptions { CellPrefix = "coordinated" }
            });
        var operation = await CreateCoordinatedOperationAsync(store, priorRevisionAvailable: true);
        await DriveUntilContainerChildCreatedAsync(store, reconciler, operation.OperationId);

        (await store.TryAcquireLeaseAsync(RestoreDeployAdmission.CellOwnerId, "another-deploy", TimeSpan.FromMinutes(2)))
            .Should().BeTrue();
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        var waiting = (await store.GetAsync(operation.OperationId))!;
        waiting.Status.Should().NotBe(WorkflowOperationStatus.RollbackRequested);
        var step = waiting.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout);
        step.Status.Should().NotBe(CoordinatedReleaseStepStatus.Failed);
        step.Detail.Should().Contain("will be retried");

        await store.ReleaseLeaseAsync(RestoreDeployAdmission.CellOwnerId, "another-deploy");
        backend.AdmissionAlarmReason = null;
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        provider.CandidateStarts.Should().Be(1, "the held rollout is submitted once admission is free");
    }

    private static async Task<WorkflowOperationRecord> DriveUntilContainerChildCreatedAsync(
        InMemoryWorkflowOperationStore store, CoordinatedReleaseReconciler reconciler, string operationId)
    {
        for (var cycle = 0; cycle < 10; cycle++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operationId);
            var current = (await store.GetAsync(operationId))!;
            if (!string.IsNullOrWhiteSpace(current.CoordinatedRelease?.ContainerOperationId))
            {
                return current;
            }

            if (current.Status == WorkflowOperationStatus.AwaitingApproval)
            {
                await CoordinatedGateTestApproval.ApproveAsync(store, current);
            }
        }

        throw new InvalidOperationException("The container rollout child was never created.");
    }

    private sealed record ProductionReconcilerSetup(
        InMemoryWorkflowOperationStore Store,
        ReplicaPairDeployBackend Backend,
        FaultingMetadataStep Metadata)
    {
        public LocalDeployTargetRegistry Registry { get; init; } = new();

        public TimeSpan AdmissionHoldLimit { get; init; } = TimeSpan.FromMinutes(30);

        public RestoreCellOptions? RestoreCell { get; init; }
    }
}
