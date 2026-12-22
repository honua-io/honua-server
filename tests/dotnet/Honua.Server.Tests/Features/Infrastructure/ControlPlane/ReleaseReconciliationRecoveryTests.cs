// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.ReleaseRecoveryTestFixtures;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ReleaseReconciliationRecoveryTests
{
    [UnitTest]
    public async Task CoordinatedMetadataRollbackAsync_ConcurrentAdvance_PreservesMetadataAndUsesCas()
    {
        var harness = new RecordingWorkflowHarness();
        const string childId = "meta-child-1";
        var initial = CreateMetadataOperation(childId, WorkflowOperationStatus.Reconciling, MetadataReleaseStage.MetadataApply) with
        {
            MetadataRelease = CreateMetadataContext(null, null, [])
        };
        await harness.Store.TryCreateAsync(initial);
        InstallConcurrentMetadataAdvance(harness, childId);

        var reconciler = Substitute.For<IMetadataReleaseOperationReconciler>();
        await new CoordinatedMetadataStepExecutor(null!, reconciler, [harness.Store]).RollbackAsync(childId);

        harness.UnconditionalSetCalls.Should().Be(0, "rollback must use optimistic concurrency instead of unconditional SetAsync");
        var stored = (await harness.Store.GetAsync(childId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.RollbackRequested);
        stored.MetadataRelease.PriorRevision.Should().Be(7);
        stored.MetadataRelease.CandidateRevision.Should().Be(8);
        stored.MetadataRelease.OwnedOperations.Should().ContainSingle(op => op.FieldName == NewField);
        await reconciler.Received(1).ReconcileMetadataReleaseAsync(childId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CoordinatedMetadataRollbackAsync_TerminalChild_DoesNotOverwriteStatus()
    {
        var harness = new RecordingWorkflowHarness();
        const string childId = "meta-child-terminal";
        await harness.Store.TryCreateAsync(CreateMetadataOperation(childId, WorkflowOperationStatus.ManualInterventionRequired, MetadataReleaseStage.Failed));

        var reconciler = Substitute.For<IMetadataReleaseOperationReconciler>();
        await new CoordinatedMetadataStepExecutor(null!, reconciler, [harness.Store]).RollbackAsync(childId);

        var stored = (await harness.Store.GetAsync(childId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.Failed);
        harness.UnconditionalSetCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task CoordinatedMetadataRollbackAsync_FailedChild_ClaimsRollbackSoTheContainerCanUnwind()
    {
        var harness = new RecordingWorkflowHarness();
        const string childId = "meta-child-failed";
        await harness.Store.TryCreateAsync(CreateMetadataOperation(childId, WorkflowOperationStatus.Failed, MetadataReleaseStage.Failed) with
        {
            CompletedAt = DateTimeOffset.UtcNow
        });
        var reconciler = Substitute.For<IMetadataReleaseOperationReconciler>();

        await new CoordinatedMetadataStepExecutor(null!, reconciler, [harness.Store]).RollbackAsync(childId);

        var stored = (await harness.Store.GetAsync(childId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.CompletedAt.Should().BeNull();
        await reconciler.Received(1).ReconcileMetadataReleaseAsync(childId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_SloWatchHitsPermanentDatabaseError_RequestsRollback()
    {
        var stored = await RunFailingSloWatchAsync(new PermanentDatabaseException(), transientFailureSince: null);

        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_SloWatchKeepsFailingTransientlyPastTheRetryLimit_RequestsRollback()
    {
        var stored = await RunFailingSloWatchAsync(new TransientDatabaseException(), PastRetryLimit());

        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.TransientFailureSince.Should().BeNull();
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_SloWatchFailsTransiently_StartsTheRetryWindowAndKeepsTheRevision()
    {
        var stored = await RunFailingSloWatchAsync(new TransientDatabaseException(), transientFailureSince: null);

        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        stored.TransientFailureSince.Should().NotBeNull();
    }

    [UnitTest]
    public async Task CoordinatedReleaseReconciler_KeepsFailingTransientlyPastTheRetryLimit_RequiresManualIntervention()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateCoordinatedOperation("coord-retry-limit") with { TransientFailureSince = PastRetryLimit() };
        await harness.Store.TryCreateAsync(op);
        var container = Substitute.For<ICoordinatedContainerStepExecutor>();
        container.ObserveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<CoordinatedStepResult>>(_ => throw new HttpRequestException("still unreachable"));
        var reconciler = new CoordinatedReleaseReconciler(
            harness.Store, container, Substitute.For<ICoordinatedMetadataStepExecutor>(), NullLogger<CoordinatedReleaseReconciler>.Instance);

        await ((Func<Task>)(() => reconciler.ReconcileCoordinatedReleaseAsync(op.OperationId))).Should().ThrowAsync<HttpRequestException>();

        (await harness.Store.GetAsync(op.OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task CoordinatedReleaseReconciler_PassCompletesAfterTransientFailure_ClearsTheRetryWindow()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateCoordinatedOperation("coord-recovered") with { TransientFailureSince = DateTimeOffset.UtcNow.AddMinutes(-5) };
        await harness.Store.TryCreateAsync(op);
        var container = Substitute.For<ICoordinatedContainerStepExecutor>();
        container.ObserveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CoordinatedStepResult { Outcome = CoordinatedStepOutcome.Pending });

        await new CoordinatedReleaseReconciler(
                harness.Store, container, Substitute.For<ICoordinatedMetadataStepExecutor>(), NullLogger<CoordinatedReleaseReconciler>.Instance)
            .ReconcileCoordinatedReleaseAsync(op.OperationId);

        var stored = (await harness.Store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        stored.TransientFailureSince.Should().BeNull();
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_TransientFailure_DefersWithoutManualIntervention()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-transient", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.Backup) with
        {
            MetadataRelease = CreateMetadataContext(null, null, []) with { CurrentStage = MetadataReleaseStage.Backup }
        };
        await harness.Store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        activator.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns<Task<MetadataV2GraphSnapshot>>(_ => throw new HttpRequestException("transient network blip"));

        var act = () => CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator })
            .ReconcileMetadataReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<HttpRequestException>();

        var stored = (await harness.Store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.Backup);
    }

    [UnitTest]
    public async Task CoordinatedReleaseReconciler_TransientFailure_DefersWithoutManualIntervention()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateCoordinatedOperation("coord-transient");
        await harness.Store.TryCreateAsync(op);

        var container = Substitute.For<ICoordinatedContainerStepExecutor>();
        container.ObserveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<CoordinatedStepResult>>(_ => throw new AggregateException(
                new InvalidOperationException("wrapper"),
                new TimeoutException("inner timeout")));

        var reconciler = new CoordinatedReleaseReconciler(
            harness.Store, container, Substitute.For<ICoordinatedMetadataStepExecutor>(), NullLogger<CoordinatedReleaseReconciler>.Instance);
        var act = () => reconciler.ReconcileCoordinatedReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<AggregateException>();

        (await harness.Store.GetAsync(op.OperationId))!.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_ServicePublicationAfterRebase_UsesDistinctEtlOperationId()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-rebase", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.ServicePublication) with
        {
            MetadataRelease = CreateMetadataContext(2, 3, []) with { CurrentStage = MetadataReleaseStage.ServicePublication, RebaseCount = 1 }
        };
        await harness.Store.TryCreateAsync(op);

        string? capturedDispatchId = null;
        var dispatcher = Substitute.For<IMetadataReleaseDataJobDispatcher>();
        dispatcher.DispatchAndAwaitAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { capturedDispatchId = call.ArgAt<string>(1); return true; });

        await CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Dispatcher = dispatcher })
            .ReconcileMetadataReleaseAsync(op.OperationId);

        capturedDispatchId.Should().NotBeNull().And.NotBe(op.OperationId).And.Contain("-r1");
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_ServicePublicationTransientReadError_DefersWithoutDiscardingCandidate()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-etl-transient", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.ServicePublication) with
        {
            MetadataRelease = CreateMetadataContext(1, 2, []) with { CurrentStage = MetadataReleaseStage.ServicePublication }
        };
        await harness.Store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var dispatcher = Substitute.For<IMetadataReleaseDataJobDispatcher>();
        dispatcher.DispatchAndAwaitAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new HttpRequestException("transient job store read error"));

        var act = () => CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator, Dispatcher = dispatcher })
            .ReconcileMetadataReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<HttpRequestException>();

        await activator.DidNotReceive().DiscardAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        (await harness.Store.GetAsync(op.OperationId))!.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public async Task MetadataReleaseDataJobDispatcher_OnTimeout_RequestsCancellationOnEtlJob()
    {
        var jobStore = CreateInMemoryJobStore();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(LocalBatchComputeBackend.BackendId);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);

        var dispatcher = new MetadataReleaseDataJobDispatcher(jobStore, [backend])
        {
            MaxWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1)
        };
        var act = () => dispatcher.DispatchAndAwaitAsync(CreateExecutionPlan() with { DataPopulateWorkloadId = "populate-1" }, "meta-timeout");
        await act.Should().ThrowAsync<MetadataReleaseDataJobTimeoutException>();

        var job = await jobStore.GetAsync("metadata-release-etl-meta-timeout");
        job.Should().NotBeNull();
        job!.CancellationRequestedAt.Should().NotBeNull();
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_EtlTransientTimeout_DefersWithoutAbandoningCandidate()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-etl-store-timeout", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.ServicePublication) with
        {
            MetadataRelease = CreateMetadataContext(1, 2, []) with { CurrentStage = MetadataReleaseStage.ServicePublication }
        };
        await harness.Store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var dispatcher = Substitute.For<IMetadataReleaseDataJobDispatcher>();
        dispatcher.DispatchAndAwaitAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new TimeoutException("transient backing-store timeout"));

        var act = () => CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator, Dispatcher = dispatcher })
            .ReconcileMetadataReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<TimeoutException>();

        await activator.DidNotReceive().DiscardAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        (await harness.Store.GetAsync(op.OperationId))!.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_SmokeThrowsNonTransient_AbandonsCandidate()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-smoke-throw", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.Smoke) with
        {
            MetadataRelease = CreateMetadataContext(1, 2, []) with { CurrentStage = MetadataReleaseStage.Smoke }
        };
        await harness.Store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var smoke = Substitute.For<IMetadataReleaseSmokeChecker>();
        smoke.RunAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<MetadataReleaseSmokeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MetadataReleaseSmokeResult>>(_ => throw new InvalidOperationException("smoke query crashed"));

        await CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator, Smoke = smoke })
            .ReconcileMetadataReleaseAsync(op.OperationId);

        await activator.Received(1).DiscardAsync(2, Arg.Any<CancellationToken>());
        var stored = (await harness.Store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Failed);
        stored.MetadataRelease!.Blockers.Should().Contain("metadata-release-candidate-smoke-failed");
    }

    [UnitTest]
    public async Task MetadataReleaseReconciler_SloWatchThrowsNonTransient_RequestsRollback()
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-slo-throw", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.SloWatch) with
        {
            MetadataRelease = CreateMetadataContext(1, 2, []) with { CurrentStage = MetadataReleaseStage.SloWatch, ActivatedAt = DateTimeOffset.UtcNow }
        };
        await harness.Store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        activator.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(CreateMinimalSnapshot(2, "etag-2"));
        var smoke = Substitute.For<IMetadataReleaseSmokeChecker>();
        smoke.RunAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<MetadataReleaseSmokeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MetadataReleaseSmokeResult>>(_ => throw new InvalidOperationException("live smoke crashed"));

        await CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator, Smoke = smoke })
            .ReconcileMetadataReleaseAsync(op.OperationId);

        var stored = (await harness.Store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.RollbackRequested);
    }

    private static DateTimeOffset PastRetryLimit()
        => DateTimeOffset.UtcNow - ReleaseReconciliationTransientErrors.RetryLimit - TimeSpan.FromMinutes(1);

    private static async Task<WorkflowOperationRecord> RunFailingSloWatchAsync(Exception smokeFailure, DateTimeOffset? transientFailureSince)
    {
        var harness = new RecordingWorkflowHarness();
        var op = CreateMetadataOperation("meta-slo-database", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.SloWatch) with
        {
            TransientFailureSince = transientFailureSince
        };
        await harness.Store.TryCreateAsync(op);
        var activator = Substitute.For<IMetadataReleaseActivator>();
        activator.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(CreateMinimalSnapshot(2, "etag-2"));
        var smoke = Substitute.For<IMetadataReleaseSmokeChecker>();
        smoke.RunAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<MetadataReleaseSmokeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MetadataReleaseSmokeResult>>(_ => throw smokeFailure);
        try
        {
            await CreateMetadataReconciler(harness.Store, new ReconcilerDeps { Activator = activator, Smoke = smoke })
                .ReconcileMetadataReleaseAsync(op.OperationId);
        }
        catch (TransientDatabaseException deferred)
        {
            deferred.Should().BeSameAs(smokeFailure);
        }

        return (await harness.Store.GetAsync(op.OperationId))!;
    }

    private sealed class PermanentDatabaseException() : System.Data.Common.DbException("column does not exist")
    {
        public override bool IsTransient => false;
    }

    private sealed class TransientDatabaseException() : System.Data.Common.DbException("connection lost")
    {
        public override bool IsTransient => true;
    }

    private static void InstallConcurrentMetadataAdvance(RecordingWorkflowHarness harness, string childId)
    {
        var done = false;
        harness.OnBeforeTrySet = async () =>
        {
            if (done) return;
            done = true;
            var current = (await harness.Store.GetAsync(childId))!;
            await harness.Store.TrySetAsync(current with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                MetadataRelease = current.MetadataRelease! with
                {
                    PriorRevision = 7,
                    PriorEtag = "etag-7",
                    CandidateRevision = 8,
                    CandidateEtag = "etag-8",
                    OwnedOperations = [new MetadataReleaseScriptOperation { Kind = MetadataReleaseScriptOperationKind.AddColumn, ResourceSemanticId = "parcels", FieldName = NewField }]
                }
            });
        };
    }

    private sealed class ReconcilerDeps
    {
        public IMetadataReleaseActivator? Activator { get; init; }
        public IMetadataReleaseDataJobDispatcher? Dispatcher { get; init; }
        public IMetadataReleaseSmokeChecker? Smoke { get; init; }
    }

    private static MetadataReleaseReconciler CreateMetadataReconciler(IWorkflowOperationStore store, ReconcilerDeps deps)
        => new(store, Substitute.For<IMetadataReleasePreflightGate>(), Substitute.For<IMetadataReleaseScriptExecutor>(),
            deps.Dispatcher ?? Substitute.For<IMetadataReleaseDataJobDispatcher>(),
            deps.Activator ?? Substitute.For<IMetadataReleaseActivator>(),
            deps.Smoke ?? Substitute.For<IMetadataReleaseSmokeChecker>(),
            NullLogger<MetadataReleaseReconciler>.Instance);
}
