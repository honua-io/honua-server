// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.ReleaseRecoveryTestFixtures;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class DeployRollbackRecoveryTests
{
    [UnitTest]
    public async Task DurableRestoreReconcileAsync_ReleaseCellThrowsAfterSucceeded_KeepsSucceeded()
    {
        var harness = new RecordingWorkflowHarness();
        var (restore, payload, proposal) = CreateRestoreFixture(new RestoreSeed { RestoreId = "restore-1", ProposalId = "prop-1", DesiredChar = "a", CurrentChar = "b" });
        await harness.Store.TryCreateAsync(restore);
        await harness.Store.TryCreateAsync(CreateSucceededChildDeploy(restore.PreMigrationRestore!.DeployOperationId!, payload.DesiredRevision));

        var cellLeaseAttempts = 0;
        harness.OnTryAcquireLease = key => key == RestoreDeployAdmission.CellOwnerId && Interlocked.Increment(ref cellLeaseAttempts) == 1
            ? throw new HttpRequestException("transient store outage during cell release")
            : true;

        using var worker = CreateRestoreWorker(harness.Store, proposal, payload.DesiredRevision);
        await worker.ReconcileAsync(restore.OperationId, CancellationToken.None);

        (await harness.Store.GetAsync(restore.OperationId))!.Status.Should().Be(WorkflowOperationStatus.Succeeded);
    }

    [UnitTheory]
    [InlineData(0, WorkflowOperationStatus.Reconciling)]
    [InlineData(5, WorkflowOperationStatus.Reconciling)]
    [InlineData(31, WorkflowOperationStatus.Failed)]
    public async Task DurableRestoreReconcileAsync_TransientErrorInAwaitingDeploy_RetriesUntilTheLimit(
        int minutesOfFailures, WorkflowOperationStatus expected)
    {
        var harness = new RecordingWorkflowHarness();
        var (restore, payload, proposal) = CreateRestoreFixture(new RestoreSeed { RestoreId = "restore-2", ProposalId = "prop-2", DesiredChar = "c", CurrentChar = "d" });
        await harness.Store.TryCreateAsync(restore with
        {
            TransientFailureSince = minutesOfFailures == 0 ? null : DateTimeOffset.UtcNow.AddMinutes(-minutesOfFailures)
        });
        var deployId = restore.PreMigrationRestore!.DeployOperationId!;
        harness.OnGet = id => { if (id == deployId) throw new HttpRequestException("transient read error"); };

        using var worker = CreateRestoreWorker(harness.Store, proposal, payload.DesiredRevision);
        await worker.ReconcileAsync(restore.OperationId, CancellationToken.None);

        var settled = (await harness.Store.GetAsync(restore.OperationId))!;
        settled.Status.Should().Be(expected);
        if (expected == WorkflowOperationStatus.Reconciling)
        {
            settled.TransientFailureSince.Should().NotBeNull();
            settled.UpdatedAt.Should().Be(restore.UpdatedAt);
        }
    }

    [UnitTest]
    public async Task RequestRollbackAsync_TransientRollbackObservation_MarksRetryableAndKeepsRollbackIntent()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("aws-lambda-gitops");
        backend.TargetKind.Returns(DeployTargetKind.AwsLambda);
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(call => new DeployObservation
            {
                Status = call.Arg<WorkflowOperationRecord>().Status,
                Message = "Lambda alias rollback failed due to a transient AWS error.",
                IsTransientFailure = true
            });

        var service = CreateDeployService(harness.Store, backend, CreateTargetRegistry("lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops"));
        var opRecord = CreateDeployOperation(new DeploySeed { OperationId = "dep-1", TargetId = "lambda-prod", Kind = DeployTargetKind.AwsLambda, Backend = "aws-lambda-gitops", Status = WorkflowOperationStatus.Reconciling });
        await harness.Store.TryCreateAsync(opRecord);

        var updated = await service.RequestRollbackAsync(new RollbackRequest(opRecord.OperationId, "alice", "bad deploy"));

        updated.Should().NotBeNull();
        updated!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        updated.CurrentPhase.Should().Contain("retry");
        updated.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public Task RequestRollbackAsync_ProviderKeepsThrottling_IsReDrivenByTheReconciler()
        => AssertRollbackIsReDrivenAsync(() => Throttled);

    [UnitTest]
    public Task RequestRollbackAsync_ProviderConnectionDropsOnRetry_IsReDrivenByTheReconciler()
        => AssertRollbackIsReDrivenAsync(() => throw new IOException("the executor connection dropped"));

    private static readonly DeployObservation Throttled =
        new() { Status = WorkflowOperationStatus.RollbackRequested, IsTransientFailure = true, Message = "Throttled." };

    private static async Task AssertRollbackIsReDrivenAsync(Func<DeployObservation> firstRetry)
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("aws-lambda-gitops");
        backend.TargetKind.Returns(DeployTargetKind.AwsLambda);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested, Message = "Alias still serves the candidate." });
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(
            _ => Throttled,
            _ => firstRetry(),
            _ => new DeployObservation { Status = WorkflowOperationStatus.RolledBack, ObservedRevision = "sha256:old" });
        var registry = CreateTargetRegistry("lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops");
        var operation = CreateDeployOperation(new DeploySeed { OperationId = "dep-redrive", TargetId = "lambda-prod", Kind = DeployTargetKind.AwsLambda, Backend = "aws-lambda-gitops", Status = WorkflowOperationStatus.Reconciling });
        await harness.Store.TryCreateAsync(operation);
        await CreateDeployService(harness.Store, backend, registry).RequestRollbackAsync(new RollbackRequest(operation.OperationId, "alice", "bad deploy"));
        var reconciler = new DeployWorkflowReconciler(
            harness.Store, registry, [backend], Substitute.For<IDeployTelemetrySignalEvaluator>(), NullLogger<DeployWorkflowReconciler>.Instance);

        await reconciler.ReconcileWorkflowOperationAsync(operation.OperationId);
        (await harness.Store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        await reconciler.ReconcileWorkflowOperationAsync(operation.OperationId);

        (await harness.Store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        await backend.Received(3).RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task DeployReconciler_RollbackRetryThrowsAPermanentError_RequiresManualIntervention()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("aws-lambda-gitops");
        backend.TargetKind.Returns(DeployTargetKind.AwsLambda);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(
            _ => new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested, IsTransientFailure = true },
            _ => throw new InvalidOperationException("the previous revision no longer exists"));
        var registry = CreateTargetRegistry("lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops");
        var operation = CreateDeployOperation(new DeploySeed { OperationId = "dep-permanent", TargetId = "lambda-prod", Kind = DeployTargetKind.AwsLambda, Backend = "aws-lambda-gitops", Status = WorkflowOperationStatus.Reconciling });
        await harness.Store.TryCreateAsync(operation);
        await CreateDeployService(harness.Store, backend, registry).RequestRollbackAsync(new RollbackRequest(operation.OperationId, "alice", "bad deploy"));

        await new DeployWorkflowReconciler(
                harness.Store, registry, [backend], Substitute.For<IDeployTelemetrySignalEvaluator>(), NullLogger<DeployWorkflowReconciler>.Instance)
            .ReconcileWorkflowOperationAsync(operation.OperationId);

        (await harness.Store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task RequestRollbackAsync_TransientFailureLosesToAConcurrentObservation_StillRecordsTheRetry()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("aws-lambda-gitops");
        backend.TargetKind.Returns(DeployTargetKind.AwsLambda);
        const string operationId = "dep-interleaved";
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var claimed = (await harness.Store.GetAsync(operationId))!;
            await harness.Store.TrySetAsync(claimed with { CurrentPhase = "Observed while the provider call was running." });
            return new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested, IsTransientFailure = true, Message = "Throttled." };
        });
        await harness.Store.TryCreateAsync(CreateDeployOperation(new DeploySeed { OperationId = operationId, TargetId = "lambda-prod", Kind = DeployTargetKind.AwsLambda, Backend = "aws-lambda-gitops", Status = WorkflowOperationStatus.Reconciling }));

        var updated = await CreateDeployService(harness.Store, backend, CreateTargetRegistry("lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops"))
            .RequestRollbackAsync(new RollbackRequest(operationId, "alice", "bad deploy"));

        updated!.Deploy!.Parameters.Should().ContainKey(DeployWorkflowReconciler.RollbackTransientAttemptsParameterKey);
    }

    [UnitTest]
    public async Task DeployReconciler_ForwardStatusOutlastsTheRollbackTimeout_RequiresManualIntervention()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Succeeded, ObservedRevision = "sha256:new" });
        var operation = CreateDeployOperation(new DeploySeed { OperationId = "dep-stuck", TargetId = "k8s-prod", Kind = DeployTargetKind.Kubernetes, Backend = "honua-gitops-kubernetes", Status = WorkflowOperationStatus.RollbackRequested });
        await harness.Store.TryCreateAsync(operation with
        {
            Deploy = operation.Deploy! with
            {
                Parameters = new Dictionary<string, string>
                {
                    [DeployWorkflowReconciler.RollbackObservationStartedAtParameterKey] = DateTimeOffset.UtcNow.AddHours(-1).ToString("O")
                }
            }
        });

        await new DeployWorkflowReconciler(
                harness.Store,
                CreateTargetRegistry("k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes"),
                [backend],
                Substitute.For<IDeployTelemetrySignalEvaluator>(),
                NullLogger<DeployWorkflowReconciler>.Instance)
            .ReconcileWorkflowOperationAsync(operation.OperationId);

        (await harness.Store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task RequestRollbackAsync_NonRollbackStatusReturned_PreservesRollbackRequested()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Succeeded, Message = "Stale forward success" });

        var service = CreateDeployService(harness.Store, backend, CreateTargetRegistry("k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes"));
        var opRecord = CreateDeployOperation(new DeploySeed { OperationId = "dep-2", TargetId = "k8s-prod", Kind = DeployTargetKind.Kubernetes, Backend = "honua-gitops-kubernetes", Status = WorkflowOperationStatus.Reconciling });
        await harness.Store.TryCreateAsync(opRecord);

        var updated = await service.RequestRollbackAsync(new RollbackRequest(opRecord.OperationId, "alice", "rollback now"));

        updated.Should().NotBeNull();
        updated!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        updated.CompletedAt.Should().BeNull();
        updated.CurrentPhase.Should().Contain("retry");
    }

    [UnitTest]
    public async Task DeployReconciler_WhenRollbackRequested_IgnoresForwardObserveStatus()
    {
        var harness = new RecordingWorkflowHarness();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Succeeded, ObservedRevision = "sha256:new", Message = "Stale forward observation" });

        var reconciler = new DeployWorkflowReconciler(
            harness.Store,
            CreateTargetRegistry("k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes"),
            [backend],
            Substitute.For<IDeployTelemetrySignalEvaluator>(),
            NullLogger<DeployWorkflowReconciler>.Instance);
        var opRecord = CreateDeployOperation(new DeploySeed { OperationId = "dep-rb", TargetId = "k8s-prod", Kind = DeployTargetKind.Kubernetes, Backend = "honua-gitops-kubernetes", Status = WorkflowOperationStatus.RollbackRequested });
        await harness.Store.TryCreateAsync(opRecord);

        await reconciler.ReconcileWorkflowOperationAsync(opRecord.OperationId);

        var stored = (await harness.Store.GetAsync(opRecord.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.CompletedAt.Should().BeNull();
    }

    [UnitTest]
    public void DeployTelemetryPolicy_SplitRolloutWithAggregateSelectorFallback_IsRejected()
    {
        var spec = new DeployOperationSpec
        {
            TargetId = "ecs-prod",
            TargetKind = DeployTargetKind.AwsEcs,
            Backend = "aws-ecs-alb",
            Environment = "prod",
            TargetName = "api",
            DesiredRevision = "sha256:new",
            Parameters = new Dictionary<string, string>
            {
                ["telemetry.connection"] = "prod-prom",
                ["telemetry.prometheus.selector"] = "app=\"honua\"",
                ["aws.ecs.canary_weight_percentage"] = "10"
            }
        };

        var policy = DeployTelemetryPolicy.Parse(spec);

        policy.Should().NotBeNull();
        policy!.IsCandidateScoped.Should().BeFalse();
        policy.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public void DeployTelemetryPolicy_SplitRolloutWithCanaryJobAndAggregateSelector_IsRejected()
    {
        var spec = new DeployOperationSpec
        {
            TargetId = "ecs-prod",
            TargetKind = DeployTargetKind.AwsEcs,
            Backend = "aws-ecs-alb",
            Environment = "prod",
            TargetName = "api",
            DesiredRevision = "sha256:new",
            Parameters = new Dictionary<string, string>
            {
                ["telemetry.connection"] = "prod-prom",
                ["telemetry.prometheus.canary_job"] = "honua-canary",
                ["telemetry.prometheus.selector"] = "app=\"honua\"",
                ["aws.ecs.canary_weight_percentage"] = "10"
            }
        };

        var policy = DeployTelemetryPolicy.Parse(spec);

        policy.Should().NotBeNull();
        policy!.IsCandidateScoped.Should().BeFalse();
        policy.IsValid.Should().BeFalse();
    }

    private static DurableRestoreWorker CreateRestoreWorker(IWorkflowOperationStore store, OperationProposal proposal, string desiredRevision)
    {
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        var deployService = new DeployWorkflowService(
            Substitute.For<IDeployTargetRegistry>(), [store], [], Substitute.For<IOperatorApprovalEvaluator>(), NullLogger<DeployWorkflowService>.Instance);
        var audit = Substitute.For<IPreMigrationRestoreAudit>();
        audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(true);
        return new DurableRestoreWorker(store, proposals, null!, new DeployOperationExecutor(deployService),
            CreatePassingVerifier(desiredRevision, 42), audit, NullLogger<DurableRestoreWorker>.Instance);
    }

    private static DeployWorkflowService CreateDeployService(IWorkflowOperationStore store, IDeployBackend backend, IDeployTargetRegistry registry)
        => new(registry, [store], [backend], Substitute.For<IOperatorApprovalEvaluator>(), NullLogger<DeployWorkflowService>.Instance);
}
