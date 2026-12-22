// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class DeployWorkflowServiceTests
{
    private const string ServingRevision = "sha256:serving";

    private static DeploySubmissionResult Prepared
        => new() { Status = WorkflowOperationStatus.Submitted, ObservedRevision = ServingRevision };

    [UnitTest]
    public async Task SubmitAsync_ResumableBackend_RecordsTheServingRevisionBeforeStarting()
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateOperationRecord(WorkflowOperationStatus.Planned);
        await store.TryCreateAsync(operation);
        string? recordedBeforeStart = null;
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        backend.When(candidate => candidate.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()))
            .Do(_ => recordedBeforeStart = store.GetAsync(operation.OperationId).Result!.Deploy!.CurrentRevision);

        await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        recordedBeforeStart.Should().Be(ServingRevision);
    }

    [UnitTest]
    public async Task SubmitAsync_EcsTarget_KeepsTheReconcilerOutUntilTheAnswerIsRecorded()
    {
        var store = new TestWorkflowOperationStore();
        var operation = PlannedEcsDeploy();
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        var reconcilerEntered = true;
        backend.When(candidate => candidate.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()))
            .Do(_ => reconcilerEntered = store.TryAcquireLeaseAsync(operation.OperationId, "reconciler", TimeSpan.FromMinutes(1)).Result);

        await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        reconcilerEntered.Should().BeFalse();
    }

    [UnitTest]
    public async Task SubmitAsync_OperationRolledBackDuringPreparation_DoesNotStartTheDeploy()
    {
        var store = new TestWorkflowOperationStore();
        var operation = PlannedEcsDeploy();
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        ((IResumableDeployBackend)backend).PrepareSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var claimed = (await store.GetAsync(operation.OperationId))!;
                await store.TrySetAsync(claimed with { Status = WorkflowOperationStatus.RollbackRequested });
                return Prepared;
            });

        var result = await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        result!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await backend.DidNotReceive().StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_PreparationFailsAfterARollback_KeepsTheRollback()
    {
        var store = new TestWorkflowOperationStore();
        var operation = PlannedEcsDeploy();
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        ((IResumableDeployBackend)backend).PrepareSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeploySubmissionResult>>(async _ =>
            {
                var claimed = (await store.GetAsync(operation.OperationId))!;
                await store.TrySetAsync(claimed with { Status = WorkflowOperationStatus.RollbackRequested });
                throw new InvalidOperationException("The target is not configured.");
            });

        var result = await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        result!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task SubmitAsync_OperationRolledBackDuringTheProviderCall_KeepsTheRollback()
    {
        var store = new TestWorkflowOperationStore();
        var operation = PlannedEcsDeploy();
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var prepared = (await store.GetAsync(operation.OperationId))!;
                await store.TrySetAsync(prepared with { Status = WorkflowOperationStatus.RollbackRequested });
                return new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted };
            });

        var result = await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        result!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task SubmitAsync_ReconcilerObservesTheDeployBeforeTheAnswerIsRecorded_KeepsThePriorRevision()
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateOperationRecord(WorkflowOperationStatus.Planned);
        await store.TryCreateAsync(operation);
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var claimed = (await store.GetAsync(operation.OperationId))!;
                await store.TrySetAsync(claimed with
                {
                    CurrentPhase = "Observed.",
                    Deploy = claimed.Deploy! with { CurrentRevision = "sha256:new" }
                });
                return new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted, ObservedRevision = ServingRevision };
            });

        await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        (await store.GetAsync(operation.OperationId))!.Deploy!.CurrentRevision.Should().Be(ServingRevision);
    }

    [UnitTest]
    public async Task SubmitAsync_TransientErrorDuringPreparation_LeavesTheSubmissionForTheReconciler()
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateOperationRecord(WorkflowOperationStatus.Planned);
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        ((IResumableDeployBackend)backend).PrepareSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeploySubmissionResult>>(_ => throw TransientProviderError());

        var result = await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        result!.Status.Should().Be(WorkflowOperationStatus.Submitted);
        result.CurrentPhase.Should().Be(DeployWorkflowService.SubmittingPhase);
    }

    [UnitTest]
    public async Task Reconciler_SubmissionInterruptedAfterPreparation_ResumesAndKeepsTheRecordedRevision()
    {
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });

        var resumed = await ReconcileInterruptedSubmissionAsync(backend, DeployWorkflowService.SubmissionPreparedPhase);

        resumed.ProviderOperationId.Should().Be("provider-1");
        resumed.CurrentPhase.Should().Be("Submitted again.");
        resumed.Deploy!.CurrentRevision.Should().Be("sha256:old", "the provider already reports the candidate");
        await backend.DidNotReceive().ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_SubmissionInterruptedBeforePreparation_RecordsTheServingRevisionFirst()
    {
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });

        var recorded = await ReconcileInterruptedSubmissionAsync(backend, DeployWorkflowService.SubmittingPhase);

        recorded.Deploy!.CurrentRevision.Should().Be(ServingRevision);
        recorded.CurrentPhase.Should().Be(DeployWorkflowService.SubmissionPreparedPhase);
        await ((IResumableDeployBackend)backend).DidNotReceive()
            .ResumeSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_InterruptedSubmissionRefusedByTheBackend_FailsWithoutRollingBack()
    {
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        ((IResumableDeployBackend)backend).PrepareSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeploySubmissionResult { Status = WorkflowOperationStatus.Failed, Message = "The stable service is behind." });

        var refused = await ReconcileInterruptedSubmissionAsync(backend, DeployWorkflowService.SubmittingPhase);

        refused.Status.Should().Be(WorkflowOperationStatus.Failed);
        refused.ErrorMessage.Should().Be("The stable service is behind.");
        await backend.DidNotReceive().RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_InterruptedSubmissionHeldByAnAlarm_StaysResumable()
    {
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        ((IResumableDeployBackend)backend).ResumeSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeploySubmissionResult>>(_ => throw new DeployAdmissionBlockedException("A deployment alarm is firing."));

        var held = await ReconcileInterruptedSubmissionAsync(backend, DeployWorkflowService.SubmissionPreparedPhase);

        held.Status.Should().Be(WorkflowOperationStatus.Submitted);
        held.CurrentPhase.Should().Be(DeployWorkflowService.SubmissionPreparedPhase);
        held.ErrorMessage.Should().Be("A deployment alarm is firing.");
    }

    private static WorkflowOperationRecord PlannedEcsDeploy()
    {
        var planned = CreateOperationRecord(WorkflowOperationStatus.Planned);
        return planned with { Deploy = planned.Deploy! with { TargetKind = DeployTargetKind.AwsEcs } };
    }

    private static async Task<WorkflowOperationRecord> ReconcileInterruptedSubmissionAsync(IDeployBackend backend, string phase)
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateOperationRecord(WorkflowOperationStatus.Submitted) with { CurrentPhase = phase };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        return (await store.GetAsync(operation.OperationId))!;
    }

    private static IDeployBackend CreateResumableBackend(DeploySubmissionResult submission)
    {
        var backend = Substitute.For<IDeployBackend, IResumableDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(submission);
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Submitted });
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        var resumable = (IResumableDeployBackend)backend;
        resumable.CanResumeSubmission(Arg.Any<WorkflowOperationRecord>()).Returns(true);
        resumable.PrepareSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(Prepared);
        resumable.ResumeSubmissionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeploySubmissionResult
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = "provider-1",
                ObservedRevision = "sha256:new",
                Message = "Submitted again."
            });
        return backend;
    }
}
