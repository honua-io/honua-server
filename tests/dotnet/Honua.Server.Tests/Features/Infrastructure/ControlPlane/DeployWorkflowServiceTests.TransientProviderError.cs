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
    [UnitTest]
    public async Task Reconciler_TransientProviderErrorDuringCheckpointActivation_KeepsTheStepForRetry()
    {
        var backend = await ReconcileCheckpointStepWithTransientErrorAsync(ICheckpointedDeployBackend.PreparedPhase);

        await ((ICheckpointedDeployBackend)backend).Received(1)
            .ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_TransientProviderErrorDuringCutover_KeepsTheStepForRetry()
    {
        var backend = await ReconcileCheckpointStepWithTransientErrorAsync(ICheckpointedDeployBackend.CutoverPhase);

        await backend.Received(1).PromoteAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_TransientProviderErrorDuringStableHandoff_KeepsTheWindowOpenForRetry()
    {
        var store = new TestWorkflowOperationStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Reconciling });
        backend.CompleteProtectionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw TransientProviderError());
        var operation = CreateOperationRecord(WorkflowOperationStatus.Reconciling);
        operation = operation with
        {
            Deploy = operation.Deploy! with
            {
                Protection = new DeployProtectionState
                {
                    Phase = DeployProtectionPhase.Observing,
                    PreviousRevision = "sha256:old",
                    CandidateRevision = "sha256:new",
                    FirstExposureAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    ObservationDeadline = DateTimeOffset.UtcNow.AddSeconds(-1),
                    PolicyDigest = "test"
                }
            }
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        retained.CompletedAt.Should().BeNull();
        retained.Deploy!.Protection!.Phase.Should().Be(DeployProtectionPhase.Observing);
        await backend.Received(1).CompleteProtectionAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconciler_TransientProviderError_RecordsTheRetryOnTheOperation()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseActivationFailsTransiently();
        var operation = CreateOperationRecord(WorkflowOperationStatus.Submitted) with
        {
            CurrentPhase = ICheckpointedDeployBackend.PreparedPhase
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var deferred = (await store.GetAsync(operation.OperationId))!;
        deferred.Status.Should().Be(WorkflowOperationStatus.Submitted);
        deferred.CurrentPhase.Should().Be(ICheckpointedDeployBackend.PreparedPhase);
        deferred.ErrorMessage.Should().Contain("transient provider error");
        deferred.Deploy!.Parameters.Should().ContainKey(DeployWorkflowReconciler.TransientFailureSinceParameterKey);
    }

    [UnitTest]
    public async Task Reconciler_TransientProviderErrorPastTheRetryLimit_RequiresManualIntervention()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseActivationFailsTransiently();
        var operation = CreateOperationRecord(
            WorkflowOperationStatus.Submitted,
            parameters: new Dictionary<string, string>
            {
                [DeployWorkflowReconciler.TransientFailureSinceParameterKey] =
                    DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O", CultureInfo.InvariantCulture)
            }) with
        {
            CurrentPhase = ICheckpointedDeployBackend.PreparedPhase
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var escalated = (await store.GetAsync(operation.OperationId))!;
        escalated.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        escalated.CompletedAt.Should().NotBeNull();
        escalated.ErrorMessage.Should().Be(TransientProviderError().Message);
    }

    [UnitTest]
    public async Task Reconciler_PassAfterTransientProviderError_ClearsTheRetryRecord()
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseActivationSucceeds();
        var operation = CreateOperationRecord(
            WorkflowOperationStatus.Submitted,
            parameters: new Dictionary<string, string>
            {
                [DeployWorkflowReconciler.TransientFailureSinceParameterKey] =
                    DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture)
            }) with
        {
            CurrentPhase = ICheckpointedDeployBackend.PreparedPhase,
            ErrorMessage = "Retrying after a transient provider error since earlier: connection reset"
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var activated = (await store.GetAsync(operation.OperationId))!;
        activated.CurrentPhase.Should().Be(ICheckpointedDeployBackend.ActivatedPhase);
        activated.ErrorMessage.Should().BeNull();
        activated.Deploy!.Parameters.Should().NotContainKey(DeployWorkflowReconciler.TransientFailureSinceParameterKey);
    }

    private static IDeployBackend CreateBackendWhoseActivationFailsTransiently()
    {
        var backend = CreateCheckpointedBackend();
        ((ICheckpointedDeployBackend)backend).ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw TransientProviderError());
        return backend;
    }

    private static IDeployBackend CreateBackendWhoseActivationSucceeds()
    {
        var backend = CreateCheckpointedBackend();
        ((ICheckpointedDeployBackend)backend).ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Submitted });
        return backend;
    }

    private static IDeployBackend CreateCheckpointedBackend()
    {
        var backend = Substitute.For<IDeployBackend, ICheckpointedDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        ((ICheckpointedDeployBackend)backend).RequiresCheckpoint(Arg.Any<WorkflowOperationRecord>()).Returns(true);
        return backend;
    }

    private static async Task<IDeployBackend> ReconcileCheckpointStepWithTransientErrorAsync(string phase)
    {
        var store = new TestWorkflowOperationStore();
        var backend = CreateBackendWhoseActivationFailsTransiently();
        backend.PromoteAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw TransientProviderError());
        var operation = CreateOperationRecord(WorkflowOperationStatus.Submitted) with { CurrentPhase = phase };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(WorkflowOperationStatus.Submitted);
        retained.CurrentPhase.Should().Be(phase);
        retained.CompletedAt.Should().BeNull();
        return backend;
    }

    private static DeployProviderTransientException TransientProviderError()
        => new("Provider step hit a transient error.", new HttpRequestException("connection reset"));
}
