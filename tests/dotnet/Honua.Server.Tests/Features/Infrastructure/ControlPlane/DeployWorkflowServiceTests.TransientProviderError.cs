// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class DeployWorkflowServiceTests
{
    [UnitTheory]
    [InlineData(ICheckpointedDeployBackend.PreparedPhase, WorkflowOperationStatus.Submitted)]
    [InlineData(ICheckpointedDeployBackend.CutoverPhase, WorkflowOperationStatus.Submitted)]
    public async Task Reconciler_TransientProviderErrorDuringCheckpointStep_KeepsTheStepForRetry(
        string phase, WorkflowOperationStatus status)
    {
        var store = new TestWorkflowOperationStore();
        var backend = Substitute.For<IDeployBackend, ICheckpointedDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        ((ICheckpointedDeployBackend)backend).RequiresCheckpoint(Arg.Any<WorkflowOperationRecord>()).Returns(true);
        ((ICheckpointedDeployBackend)backend).ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw TransientProviderError());
        backend.PromoteAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw TransientProviderError());
        var operation = CreateOperationRecord(status) with { CurrentPhase = phase };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var retained = (await store.GetAsync(operation.OperationId))!;
        retained.Status.Should().Be(status);
        retained.CurrentPhase.Should().Be(phase);
        retained.CompletedAt.Should().BeNull();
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
    }

    private static DeployProviderTransientException TransientProviderError()
        => new("Provider step hit a transient error.", new HttpRequestException("connection reset"));
}
