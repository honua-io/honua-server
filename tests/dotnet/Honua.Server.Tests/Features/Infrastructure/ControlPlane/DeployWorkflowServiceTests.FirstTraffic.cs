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
    [UnitTest]
    public async Task Reconciler_RampCandidateWaitsForFirstTraffic_StartsTheBakeClockOnlyOnceExposed()
    {
        var store = new TestWorkflowOperationStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        ObservesStatus(backend, WorkflowOperationStatus.Submitted);
        var operation = CreateRampOperationRecord([10, 100], TimeSpan.FromMinutes(5)) with
        {
            Status = WorkflowOperationStatus.Submitted
        };
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend, AlwaysHealthyTelemetry()).ReconcileWorkflowOperationAsync(operation.OperationId);

        var waiting = (await store.GetAsync(operation.OperationId))!;
        waiting.Status.Should().Be(WorkflowOperationStatus.Submitted);
        waiting.Deploy!.TrafficExposedAt.Should().BeNull();
        waiting.Deploy.CanaryRamp!.CurrentStepStartedAt.Should().BeNull();

        ObservesStatus(backend, WorkflowOperationStatus.Reconciling);
        var firstTraffic = DateTimeOffset.UtcNow;
        await CreateReconciler(store, backend, AlwaysHealthyTelemetry()).ReconcileWorkflowOperationAsync(operation.OperationId);

        var baking = (await store.GetAsync(operation.OperationId))!;
        baking.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        baking.Deploy!.TrafficExposedAt.Should().BeOnOrAfter(firstTraffic);
        baking.Deploy.CanaryRamp!.CurrentStepStartedAt.Should().BeOnOrAfter(firstTraffic);
    }

    private static void ObservesStatus(IDeployBackend backend, WorkflowOperationStatus status)
        => backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = status, Message = "Observed." });
}
