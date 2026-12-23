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
    [UnitTest]
    public async Task SubmitAsync_TransientErrorDuringStartAsync_LeavesTaskDefinitionDeployForReconciler()
    {
        var store = new TestWorkflowOperationStore();
        var operation = PlannedEcsDeploy();
        await store.TryCreateAsync(operation);
        var backend = CreateResumableBackend(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeploySubmissionResult>>(_ => throw TransientProviderError());

        var result = await CreateService(store, backend).SubmitAsync(operation.OperationId, "alice", "Ship it");

        result!.Status.Should().Be(WorkflowOperationStatus.Submitted);
        result.CurrentPhase.Should().Be(DeployWorkflowService.SubmissionPreparedPhase);
        result.Deploy!.Parameters.Should().ContainKey(DeployWorkflowReconciler.TransientFailureSinceParameterKey);
    }

    [UnitTest]
    public async Task Reconciler_AlarmHoldWithoutTelemetryGate_RollsBackExposedCandidate()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateAlarmHeldRampBackend(DeployAdmissionHoldReason.DeploymentAlarm);
        var evaluator = Substitute.For<IDeployTelemetrySignalEvaluator>();
        var operation = CreateRampingOperation();
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend, evaluator).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await backend.Received(1).RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_AlarmHoldWithTelemetryGate_KeepsHoldingWhileTelemetryIsHealthy()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateAlarmHeldRampBackend(DeployAdmissionHoldReason.DeploymentAlarm);
        var evaluator = Substitute.For<IDeployTelemetrySignalEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployTelemetryDecision { Message = "Healthy telemetry." });
        var baseOperation = CreateRampingOperation();
        var parameters = new Dictionary<string, string>(baseOperation.Deploy!.Parameters, StringComparer.Ordinal)
        {
            ["telemetry.policy"] = "health-only",
            ["telemetry.healthz.url"] = "https://canary.example/healthz/ready"
        };
        var operation = baseOperation with { Deploy = baseOperation.Deploy with { Parameters = parameters } };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend, evaluator).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        await backend.DidNotReceive().RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task AdvanceOrPromote_FailedCanaryStepOnNonCheckpointedBackend_RollsBackExposedCandidate()
    {
        var store = new TestWorkflowOperationStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new DeployBackendCapabilities { SupportsRollback = true, SupportsTrafficShifting = true });
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeploySubmissionResult { Status = WorkflowOperationStatus.Failed, Message = "Canary step failed." });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Reconciling, PromotionRecommended = true });
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        var evaluator = Substitute.For<IDeployTelemetrySignalEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployTelemetryDecision { Message = "Healthy telemetry." });
        var baked = CreateBakedCanary();
        var operation = baked with
        {
            Deploy = baked.Deploy! with
            {
                TargetKind = DeployTargetKind.Kubernetes,
                Backend = "honua-gitops-kubernetes",
                TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                CanaryRamp = baked.Deploy.CanaryRamp! with
                {
                    CurrentStepStartedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
                }
            }
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend, evaluator).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await backend.Received(1).RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    private static IDeployBackend CreateAlarmHeldRampBackend(DeployAdmissionHoldReason holdReason)
    {
        var backend = Substitute.For<IDeployBackend, ICheckpointedDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        ((ICheckpointedDeployBackend)backend).RequiresCheckpoint(Arg.Any<WorkflowOperationRecord>()).Returns(true);
        backend.StartAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeploySubmissionResult>>(_ => throw new DeployAdmissionBlockedException("Deployment alarms are not OK.", holdReason));
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                PromotionRecommended = true,
                ObservedRevision = "sha256:new",
                Message = "Candidate healthy."
            });
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        return backend;
    }
}
