// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class DeployWorkflowServiceTests
{
    [UnitTheory]
    [InlineData(ICheckpointedDeployBackend.CutoverPhase)]
    [InlineData(ICheckpointedDeployBackend.RampPhase)]
    public async Task Reconciler_FailedTrafficStepWithAThrottledRollback_RetriesTheRollback(string trafficStep)
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseTrafficStepsFail();
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(
            new DeployObservation { Status = WorkflowOperationStatus.Reconciling, IsTransientFailure = true },
            new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        var operation = CreateRampingOperation() with { CurrentPhase = trafficStep };
        await store.TryCreateAsync(operation);
        var reconciler = CreateReconciler(store, backend);

        await reconciler.ReconcileWorkflowOperationAsync(operation.OperationId);
        var throttled = (await store.GetAsync(operation.OperationId))!;
        await reconciler.ReconcileWorkflowOperationAsync(operation.OperationId);

        throttled.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await backend.Received(2).RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(ICheckpointedDeployBackend.CutoverPhase)]
    [InlineData(ICheckpointedDeployBackend.RampPhase)]
    public async Task Reconciler_FailedTrafficStepWhoseRollbackIsRefused_RequiresManualIntervention(string trafficStep)
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseTrafficStepsFail();
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Failed, Message = "Access denied." });
        var operation = CreateRampingOperation() with { CurrentPhase = trafficStep };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task Reconciler_ThrottledRampStepWithoutACheckpoint_RepeatsTheSameStep()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateCheckpointedBackend();
        ((ICheckpointedDeployBackend)backend).RequiresCheckpoint(Arg.Any<WorkflowOperationRecord>()).Returns(false);
        var attempts = 0;
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(_ => ++attempts == 1
            ? throw TransientProviderError()
            : Task.FromResult(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted }));
        var step = await DeployWorkflowReconciler.AdvanceOrPromoteAsync(CreateBakedCanary(), backend, CancellationToken.None);
        await store.TryCreateAsync(step);
        var reconciler = CreateReconciler(store, backend);

        await reconciler.ReconcileWorkflowOperationAsync(step.OperationId);
        await reconciler.ReconcileWorkflowOperationAsync(step.OperationId);

        attempts.Should().Be(2);
        var advanced = (await store.GetAsync(step.OperationId))!;
        advanced.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        advanced.Deploy!.CanaryRamp!.CurrentStepIndex.Should().Be(1);
        advanced.Deploy.CanaryRamp.CurrentStepStartedAt.Should().NotBeNull();
    }

    [UnitTest]
    public async Task Reconciler_ProviderOutageDuringARollback_DoesNotCountTowardsTheObservationLimit()
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateRollbackObservedSince(minutesAgo: 9, outageMinutesAgo: 8);
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, CreateBackendWithUnprovenRollback()).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task Reconciler_ShortOutageDuringAnOverdueRollback_StillRequiresManualIntervention()
    {
        var store = new TestWorkflowOperationStore();
        var operation = CreateRollbackObservedSince(minutesAgo: 9, outageMinutesAgo: 1);
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, CreateBackendWithUnprovenRollback()).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task PromoteAsync_RefusedWhileACanaryStepIsUnsent_StillSendsTheStep()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateCheckpointedBackend();
        backend.PromoteAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw new DeployAdmissionBlockedException("Targets are not healthy."));
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        await store.TryCreateAsync(CreateRampingOperation());
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = (await store.GetAsync(CreateRampingOperation().OperationId))!;
        host.DeployReviewRequest(human, operation, "promote");
        var review = await host.Authority.OpenDeployReviewAsync(operation, "promote", host.Context);
        host.DeployApproveRequest(human, operation, "promote", review);

        var refused = await CreateService(store, backend, humanApprovalAuthority: host.Authority).PromoteAsync(
            operation.OperationId, OperationHumanApprovalTestHost.Approval(human).ApprovedBy, "promote");
        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        refused.Outcome.Should().Be(DeployWorkflowService.DeployPromotionOutcome.PreconditionFailed);
        await backend.Received(1).StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    private static WorkflowOperationRecord CreateBakedCanary()
    {
        var operation = CreateRampingOperation();
        return operation with
        {
            CurrentPhase = "Canary is healthy.",
            Deploy = operation.Deploy! with { CanaryRamp = operation.Deploy.CanaryRamp! with { CurrentStepIndex = 0 } }
        };
    }

    private static WorkflowOperationRecord CreateRollbackObservedSince(int minutesAgo, int outageMinutesAgo)
        => CreateOperationRecord(
            WorkflowOperationStatus.RollbackRequested,
            parameters: new Dictionary<string, string>
            {
                [DeployWorkflowReconciler.RollbackObservationStartedAtParameterKey] = Timestamp(minutesAgo),
                [DeployWorkflowReconciler.TransientFailureSinceParameterKey] = Timestamp(outageMinutesAgo)
            });

    private static string Timestamp(int minutesAgo)
        => DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("O", CultureInfo.InvariantCulture);

    private static IDeployBackend CreateBackendWithUnprovenRollback()
    {
        var backend = CreateCheckpointedBackend();
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        return backend;
    }

    private static IDeployBackend CreateBackendWhoseTrafficStepsFail()
    {
        var backend = CreateCheckpointedBackend();
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeploySubmissionResult { Status = WorkflowOperationStatus.Failed, Message = "Candidate is unhealthy." });
        backend.PromoteAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(
            new DeployObservation { Status = WorkflowOperationStatus.Reconciling, RollbackRecommended = true, Message = "Candidate is unhealthy." });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Reconciling });
        return backend;
    }
}
