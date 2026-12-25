// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.ReleaseRecoveryTestFixtures;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class CoordinatedReleaseRollbackRequestTests
{
    private const string ReleaseId = "coord-rollback-request";
    private const string ChildId = "dep-child-1";
    private const string TargetId = "api";
    private const string BackendName = "aws-ecs-alb";

    private readonly RecordingWorkflowHarness _harness = new();
    private readonly IDeployBackend _backend = Substitute.For<IDeployBackend>();
    private readonly DeployWorkflowService _deployService;
    private bool _changingChild;

    public CoordinatedReleaseRollbackRequestTests()
    {
        _backend.BackendName.Returns(BackendName);
        _backend.TargetKind.Returns(DeployTargetKind.AwsEcs);
        _backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        _backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        _deployService = new DeployWorkflowService(
            CreateTargetRegistry(TargetId, DeployTargetKind.AwsEcs, BackendName),
            [_harness.Store],
            [_backend],
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData(DeployProtectionPhase.Observing)]
    public async Task Unwind_ChildChangesWhileTheRollbackIsRequested_RequestsItAgain(DeployProtectionPhase? protectionPhase)
    {
        await CreateChildAsync(WorkflowOperationStatus.Reconciling, protectionPhase);
        ChangeChildBeforeSaves(count: 1);

        var release = await ReconcileUnwindAsync();

        ContainerStep(release).Status.Should().Be(CoordinatedReleaseStepStatus.RollbackRequested);
        release.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        (await _harness.Store.GetAsync(ChildId))!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await _backend.Received(1).RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Unwind_ChildKeepsChanging_DoesNotRecordTheRequestAndTriesAgainOnTheNextPass()
    {
        await CreateChildAsync(WorkflowOperationStatus.Reconciling);
        ChangeChildBeforeSaves(count: int.MaxValue);

        var act = ReconcileUnwindAsync;
        await act.Should().ThrowAsync<TimeoutException>();

        var release = (await _harness.Store.GetAsync(ReleaseId))!;
        release.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        release.TransientFailureSince.Should().NotBeNull();
        ContainerStep(release).Status.Should().Be(CoordinatedReleaseStepStatus.Running);
        await _backend.DidNotReceive().RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());

        _harness.OnBeforeTrySet = null;
        await CreateReconciler().ReconcileCoordinatedReleaseAsync(ReleaseId);

        ContainerStep((await _harness.Store.GetAsync(ReleaseId))!).Status.Should().Be(CoordinatedReleaseStepStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task Unwind_ChildAlreadyFailed_RequiresManualInterventionWithoutRecordingARequest()
    {
        await CreateChildAsync(WorkflowOperationStatus.Failed);

        var release = await ReconcileUnwindAsync();

        release.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        ContainerStep(release).Status.Should().NotBe(CoordinatedReleaseStepStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task RequestRollbackAsync_DeployKeepsChanging_ReportsAConflict()
    {
        await CreateChildAsync(WorkflowOperationStatus.Reconciling);
        ChangeChildBeforeSaves(count: int.MaxValue);

        var act = () => _deployService.RequestRollbackAsync(new RollbackRequest(ChildId, "operator", "bad deploy"));

        await act.Should().ThrowAsync<ResourceConflictException>();
        await _backend.DidNotReceive().RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    private async Task CreateChildAsync(WorkflowOperationStatus status, DeployProtectionPhase? protectionPhase = null)
    {
        var child = CreateDeployOperation(new DeploySeed
        {
            OperationId = ChildId,
            TargetId = TargetId,
            Kind = DeployTargetKind.AwsEcs,
            Backend = BackendName,
            Status = status
        });
        var protection = protectionPhase is not { } phase ? null : new DeployProtectionState
        {
            Phase = phase,
            PreviousRevision = "sha256:old",
            CandidateRevision = "sha256:new",
            FirstExposureAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            ObservationDeadline = DateTimeOffset.UtcNow.AddMinutes(10),
            PolicyDigest = "test"
        };
        await _harness.Store.TryCreateAsync(child with { Deploy = child.Deploy! with { Protection = protection } });
    }

    private void ChangeChildBeforeSaves(int count)
    {
        _harness.OnBeforeTrySet = async () =>
        {
            if (_changingChild || count == 0)
            {
                return;
            }

            count--;
            _changingChild = true;
            await _harness.Store.SetAsync((await _harness.Store.GetAsync(ChildId))!);
            _changingChild = false;
        };
    }

    private async Task<WorkflowOperationRecord> ReconcileUnwindAsync()
    {
        await _harness.Store.TryCreateAsync(CreateCoordinatedOperation(ReleaseId) with { Status = WorkflowOperationStatus.RollbackRequested });
        await CreateReconciler().ReconcileCoordinatedReleaseAsync(ReleaseId);
        return (await _harness.Store.GetAsync(ReleaseId))!;
    }

    private CoordinatedReleaseReconciler CreateReconciler()
        => new(
            _harness.Store,
            new CoordinatedContainerStepExecutor(_deployService, Substitute.For<IWorkflowOperationReconciler>(), [_harness.Store]),
            Substitute.For<ICoordinatedMetadataStepExecutor>(),
            NullLogger<CoordinatedReleaseReconciler>.Instance);

    private static CoordinatedReleaseStepState ContainerStep(WorkflowOperationRecord release)
        => release.CoordinatedRelease!.Steps.Single(step => step.Step == CoordinatedReleaseStep.ContainerRollout);
}
