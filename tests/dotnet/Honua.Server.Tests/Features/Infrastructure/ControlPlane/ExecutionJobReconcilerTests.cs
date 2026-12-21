// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.ControlPlane;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Collection("ControlPlaneTransitionTelemetry")]
public sealed partial class ExecutionJobReconcilerTests
{
    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_HostStopsDuringObservation_PreservesJobForReplacementServer()
    {
        using var shutdown = new CancellationTokenSource();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeObservation>>(_ =>
            {
                shutdown.Cancel();
                throw new OperationCanceledException(shutdown.Token);
            });
        var job = CreateJobRecord("handoff", ExecutionJobStatus.Running, "aws-batch", BatchComputeTargetKind.AwsBatch)
            with
        { ProviderOperationId = "existing-batch-job" };
        var store = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(store, [backend], new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync(job.OperationId, shutdown.Token);

        var stored = (await store.GetAsync(job.OperationId))!;
        stored.Status.Should().Be(ExecutionJobStatus.Running);
        stored.ProviderOperationId.Should().Be("existing-batch-job");
        stored.CompletedAt.Should().BeNull();
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Succeeded });
        var replacement = new ExecutionJobReconciler(store, [backend], new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance);
        await replacement.ReconcileExecutionJobAsync(job.OperationId);
        (await store.GetAsync(job.OperationId))!.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await backend.DidNotReceive().StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReconcileExecutionJob_PersistedTerminalTransition_NotifiesCallbackOnce()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Succeeded });
        var job = CreateJobRecord(
            "terminal-callback",
            ExecutionJobStatus.Running,
            "aws-batch",
            BatchComputeTargetKind.AwsBatch);
        var store = new InMemoryExecutionJobStore(job);
        var callback = new RecordingTerminalCallback();
        var sut = new ExecutionJobReconciler(
            store,
            [backend],
            new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance,
            terminalCallbacks: [callback]);

        await sut.ReconcileExecutionJobAsync(job.OperationId);

        Assert.Single(callback.Calls);
        Assert.Equal(ExecutionJobStatus.Succeeded, callback.Calls[0].Job.Status);
        Assert.Equal(CancellationToken.None, callback.Calls[0].Token);

        await sut.ReconcileExecutionJobAsync(job.OperationId);

        Assert.Single(callback.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_LicenseExpiry_CancelsRemoteJobAndClearsPartialOutputs(bool expiredBeforePoll)
    {
        using var expiry = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        CancellationToken observationToken = default;
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                observationToken = call.Arg<CancellationToken>();
                expiry.Cancel();
                return new BatchComputeObservation { Status = ExecutionJobStatus.Succeeded, PercentComplete = 100 };
            });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled });
        var job = CreateJobRecord("synthetic-expired-remote", ExecutionJobStatus.Running,
            "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "synthetic-provider-job",
            ArtifactReferences = ["synthetic-partial-output"]
        };
        var store = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(store, [backend], new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance, policy);
        if (expiredBeforePoll)
        {
            expiry.Cancel();
        }

        await sut.ReconcileExecutionJobAsync(job.OperationId);

        var failed = (await store.GetAsync(job.OperationId))!;
        failed.Status.Should().Be(ExecutionJobStatus.Failed);
        failed.ErrorMessage.Should().Be("license expired");
        failed.ArtifactReferences.Should().BeEmpty();
        failed.PercentComplete.Should().NotBe(100);
        await backend.Received(1).CancelAsync(Arg.Any<ExecutionJobRecord>(),
            Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
        if (!expiredBeforePoll)
        {
            observationToken.IsCancellationRequested.Should().BeTrue();
        }
    }

    [Fact]
    public async Task ReconcileExecutionJob_BackendMissing_FailsJobRecordAndBridgesProgress()
    {
        var job = CreateJobRecord(
            operationId: "job-missing",
            status: ExecutionJobStatus.Queued,
            backend: "missing-backend",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-missing",
            GeoprocessingProgress.CreateForSubmittedJob("job-missing", "plan-missing"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            Array.Empty<IBatchComputeBackend>(),
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        var transitions = new List<MeasurementSample>();
        using var listener = CreateTransitionListener(transitions);

        await sut.ReconcileExecutionJobAsync("job-missing");

        var stored = await jobStore.GetAsync("job-missing");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Failed);
        stored.CompletedAt.Should().NotBeNull();
        stored.ErrorMessage.Should().Contain("No batch compute backend registered");

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-missing");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed);
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Failed);

        listener.RecordObservableInstruments();
        transitions.Should().NotBeEmpty(
            $"a Queued -> Failed transition must increment {ControlPlaneTelemetry.Metrics.ExecutionJobTransitions}");
        transitions.Should().Contain(sample =>
            GetTagString(sample.Tags, "honua.controlplane.execution.previous_status") == "Queued" &&
            GetTagString(sample.Tags, "honua.controlplane.execution.status") == "Failed");
    }

    [Fact]
    public async Task ReconcileExecutionJob_LocalQueuedJob_ObservesInsteadOfStarting()
    {
        var job = CreateJobRecord(
            operationId: "job-local",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-local",
            GeoprocessingProgress.CreateForSubmittedJob("job-local", "plan-local"));
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local");

        var stored = await jobStore.GetAsync("job-local");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_ClaimedLocalRetry_StaleTerminalProgress_KeepsAttemptRunning()
    {
        var job = CreateJobRecord(
            operationId: "job-local-claimed-retry",
            status: ExecutionJobStatus.Running,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            currentPhase: "Running") with
        {
            AttemptCount = 1,
            ClaimedBy = "worker-a",
            ClaimedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var previousAttemptProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-claimed-retry", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Failed,
            CurrentStageStatus = GeoprocessingStageStatus.Failed,
            ErrorMessage = "Previous attempt failed"
        };
        await progressStore.SetProgressAsync("job-local-claimed-retry", previousAttemptProgress);
        var callback = new RecordingTerminalCallback();
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance,
            terminalCallbacks: [callback]);

        await sut.ReconcileExecutionJobAsync("job-local-claimed-retry");

        var stored = await jobStore.GetAsync("job-local-claimed-retry");
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
        stored.ErrorMessage.Should().BeNull();
        callback.Calls.Should().BeEmpty();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_LocalWorkerReportsProgressOnRecord_KeepsRecordAndProjectsItOntoProgress()
    {
        var job = CreateJobRecord(
            operationId: "job-local-reporting",
            status: ExecutionJobStatus.Running,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            percentComplete: 20,
            currentPhase: "Streaming layer features") with
        {
            AttemptCount = 1,
            ClaimedBy = "worker-a",
            ClaimedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-local-reporting",
            GeoprocessingProgress.CreateForSubmittedJob("job-local-reporting", "plan-local"));
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-reporting");
        var reported = (await jobStore.GetAsync("job-local-reporting"))! with
        {
            PercentComplete = 80,
            CurrentPhase = "Writing results"
        };
        await jobStore.TrySetAsync(reported);
        await sut.ReconcileExecutionJobAsync("job-local-reporting");

        var stored = await jobStore.GetAsync("job-local-reporting");
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
        stored.PercentComplete.Should().Be(80);
        stored.CurrentPhase.Should().Be("Writing results");
        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-local-reporting");
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Running);
        progress.PercentComplete.Should().Be(80);
        progress.CurrentPhase.Should().Be("Writing results");
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReconcileExecutionJob_LocalJobFinishesDuringProjection_KeepsTerminalProgress(int readsBeforeFinish)
    {
        const string operationId = "job-local-finishing";
        var running = CreateJobRecord(
            operationId: operationId,
            status: ExecutionJobStatus.Running,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            percentComplete: 90,
            currentPhase: "Writing results") with
        {
            ProviderOperationId = operationId,
            AttemptCount = 1,
            ClaimedBy = "worker-a",
            ClaimedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(running);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(operationId, GeoprocessingProgress.CreateForSubmittedJob(operationId, "plan-local"));
        var completedAt = DateTimeOffset.UtcNow;
        var completedProgress = GeoprocessingProgress.CreateForSubmittedJob(operationId, "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Completed,
            CurrentStageStatus = GeoprocessingStageStatus.Completed,
            CompletedAt = completedAt,
            CurrentPhase = "Completed"
        };
        for (var read = 0; read < readsBeforeFinish; read++)
        {
            jobStore.ActionsAfterReads.Enqueue(() => Task.CompletedTask);
        }

        jobStore.ActionsAfterReads.Enqueue(async () =>
        {
            await jobStore.SetAsync(running with
            {
                Status = ExecutionJobStatus.Succeeded,
                PercentComplete = 100,
                CompletedAt = completedAt,
                UpdatedAt = completedAt
            });
            await progressStore.SetProgressAsync(operationId, completedProgress);
        });
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(jobStore, [backend], progressStore, NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync(operationId);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(operationId);
        progress.Should().Be(completedProgress);
    }

    [Fact]
    public async Task ReconcileExecutionJob_UnclaimedLocalRetry_StaleRunningProgress_StaysQueuedAndResetsProgress()
    {
        var job = CreateJobRecord(
            operationId: "job-local-retry",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-retry", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Running,
            CurrentStageStatus = GeoprocessingStageStatus.Pending,
            CurrentPhase = "Prior attempt progress"
        };
        await progressStore.SetProgressAsync("job-local-retry", staleProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-retry");

        var stored = await jobStore.GetAsync("job-local-retry");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued,
            "unclaimed local retries must be queue-authoritative and not promote from stale progress");
        stored.AttemptCount.Should().Be(1,
            "AttemptCount must not change when the retry is waiting for worker claim");

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-local-retry");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution,
            "stale Running progress must be reset to AwaitingExecution for admin endpoint consistency");
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Pending);
    }

    [Fact]
    public async Task ReconcileExecutionJob_UnclaimedLocalRetry_StaleTerminalProgress_StaysQueuedAndResetsProgress()
    {
        var job = CreateJobRecord(
            operationId: "job-local-retry-terminal",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-retry-terminal", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Failed,
            CurrentStageStatus = GeoprocessingStageStatus.Failed,
            ErrorMessage = "Prior attempt failed",
            StepsCompleted = 8,
            TotalSteps = 10
        };
        await progressStore.SetProgressAsync("job-local-retry-terminal", staleProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-retry-terminal");

        var stored = await jobStore.GetAsync("job-local-retry-terminal");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued,
            "stale terminal progress from the prior attempt must not re-terminate a retried job");
        stored.AttemptCount.Should().Be(1,
            "AttemptCount must not change when the retry is waiting for worker claim");

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-local-retry-terminal");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution,
            "stale Failed progress must be reset to AwaitingExecution so admin endpoints do not report terminal state");
        progress.ErrorMessage.Should().BeNull(
            "prior-attempt error message must be cleared on progress reset");
        progress.StepsCompleted.Should().Be(0,
            "prior-attempt completion counter must be reset so PercentComplete does not report a stale percentage during requeue");
    }

    [Fact]
    public async Task ReconcileExecutionJob_UnclaimedLocalRetry_AlreadyAwaitingExecution_NoRedundantWrite()
    {
        var job = CreateJobRecord(
            operationId: "job-local-retry-idempotent",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var freshProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-retry-idempotent", "plan-local");
        await progressStore.SetProgressAsync("job-local-retry-idempotent", freshProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [Substitute.For<IJobCancellationNotifier>()]);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-retry-idempotent");

        var stored = await jobStore.GetAsync("job-local-retry-idempotent");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-local-retry-idempotent");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution,
            "already-correct progress must not be overwritten");
    }

    [Fact]
    public async Task ReconcileExecutionJob_UnclaimedLocalRetryWithCancellation_CancelsDirectly()
    {
        var notifier = Substitute.For<IJobCancellationNotifier>();
        var progressStore = new InMemoryProgressStore();
        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-retry-cancel", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Running,
            CurrentStageStatus = GeoprocessingStageStatus.Pending
        };
        await progressStore.SetProgressAsync("job-retry-cancel", staleProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [notifier]);

        var job = CreateJobRecord(
            operationId: "job-retry-cancel",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1,
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-retry-cancel");

        var stored = await jobStore.GetAsync("job-retry-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Cancelled,
            "cancellation must take precedence over unclaimed-retry logic");
        stored.CompletedAt.Should().NotBeNull();
        notifier.Received(1).Cancel("job-retry-cancel");
    }

    [Fact]
    public async Task ReconcileExecutionJob_LocalQueuedWithCancellation_CancelsDirectly()
    {
        var notifier = Substitute.For<IJobCancellationNotifier>();
        var progressStore = new InMemoryProgressStore();
        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-q-cancel", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Running,
            CurrentStageStatus = GeoprocessingStageStatus.Pending
        };
        await progressStore.SetProgressAsync("job-local-q-cancel", staleProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [notifier]);

        var job = CreateJobRecord(
            operationId: "job-local-q-cancel",
            status: ExecutionJobStatus.Queued,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-q-cancel");

        var stored = await jobStore.GetAsync("job-local-q-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Cancelled,
            "Queued local jobs with cancellation must transition to Cancelled directly");
        stored.CompletedAt.Should().NotBeNull();
        notifier.Received(1).Cancel("job-local-q-cancel");
    }

    [Fact]
    public async Task ReconcileExecutionJob_NoOpObservation_SkipsPersistence()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "provider-noop",
                PercentComplete = 25,
                Message = "Processing"
            });

        var originalUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var job = CreateJobRecord(
            operationId: "job-noop",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            percentComplete: 25,
            currentPhase: "Processing") with
        {
            ProviderOperationId = "provider-noop",
            UpdatedAt = originalUpdatedAt
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-noop");

        var stored = await jobStore.GetAsync("job-noop");
        stored.Should().NotBeNull();
        stored!.UpdatedAt.Should().Be(originalUpdatedAt,
            "no-op observations must not update the record");
    }

    [Fact]
    public async Task ReconcileExecutionJob_RemoteObservation_BridgesProgressAndCompletesJob()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Succeeded,
                ProviderOperationId = "provider-123",
                PercentComplete = 100,
                Message = "Execution complete"
            });

        var job = CreateJobRecord(
            operationId: "job-remote",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            percentComplete: 25,
            currentPhase: "Running");
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-remote",
            GeoprocessingProgress.CreateForSubmittedJob("job-remote", "plan-remote"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-remote");

        var stored = await jobStore.GetAsync("job-remote");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Succeeded);
        stored.PercentComplete.Should().Be(100);
        stored.ProviderOperationId.Should().Be("provider-123");
        stored.CompletedAt.Should().NotBeNull();

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-remote");
        progress.Should().NotBeNull();
        progress!.PlanId.Should().Be("plan-remote");
        progress.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Completed);
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Completed);
        progress.PercentComplete.Should().Be(100);
        progress.CurrentPhase.Should().Be("Execution complete");
        progress.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ReconcileExecutionJob_CancellationRequested_DelegatesToBackendCancel()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = "provider-cancel-1",
                Message = "Cancelled by provider"
            });

        var job = CreateJobRecord(
            operationId: "job-cancel-remote",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            currentPhase: "Running") with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-cancel-remote",
            GeoprocessingProgress.CreateForSubmittedJob("job-cancel-remote", "plan-cancel"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-cancel-remote");

        var stored = await jobStore.GetAsync("job-cancel-remote");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Cancelled);
        stored.CompletedAt.Should().NotBeNull();
        stored.ProviderOperationId.Should().Be("provider-cancel-1");

        await backend.Received(1).CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileExecutionJob_CancelReturnsFailed_PreservesPercentCompleteAndErrorMessage()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = "provider-fail-1",
                PercentComplete = 42.5,
                Message = "Job failed before cancel was applied"
            });

        var job = CreateJobRecord(
            operationId: "job-cancel-failed",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            percentComplete: 10.0,
            currentPhase: "Processing") with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-cancel-failed",
            GeoprocessingProgress.CreateForSubmittedJob("job-cancel-failed", "plan-cancel-fail"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-cancel-failed");

        var stored = await jobStore.GetAsync("job-cancel-failed");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Failed);
        stored.CompletedAt.Should().NotBeNull();
        stored.PercentComplete.Should().Be(42.5);
        stored.ErrorMessage.Should().Be("Job failed before cancel was applied");
        stored.CurrentPhase.Should().Be("Job failed before cancel was applied");
        stored.ProviderOperationId.Should().Be("provider-fail-1");

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cancel-failed");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed);
        progress.ErrorMessage.Should().Be("Job failed before cancel was applied");
    }

    [Fact]
    public async Task ReconcileExecutionJob_CancellationRequestedButUnsupported_FallsBackToObserve()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = false });
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                PercentComplete = 50,
                Message = "Still running"
            });

        var job = CreateJobRecord(
            operationId: "job-cancel-unsupported",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-cancel-unsupported");

        var stored = await jobStore.GetAsync("job-cancel-unsupported");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
        stored.PercentComplete.Should().Be(50);

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.Received(1).ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileExecutionJob_RemoteQueuedWithProviderOperationId_ObservesInsteadOfRestarting()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "provider-already-submitted",
                PercentComplete = 10,
                Message = "Starting up"
            });

        var job = CreateJobRecord(
            operationId: "job-remote-queued",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "provider-already-submitted"
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-remote-queued");

        await backend.Received(1).ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var stored = await jobStore.GetAsync("job-remote-queued");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [Fact]
    public async Task ReconcileExecutionJob_RemoteQueuedWithAttemptCountButNoProviderId_ObservesInsteadOfRestarting()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Provisioning,
                PercentComplete = 0,
                Message = "Provisioning resources"
            });

        var job = CreateJobRecord(
            operationId: "job-attempt-marker",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            AttemptCount = 1
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-attempt-marker");

        await backend.Received(1).ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var stored = await jobStore.GetAsync("job-attempt-marker");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Provisioning);
    }

    [Fact]
    public async Task ReconcileExecutionJob_RemoteFailureWithRetryBudget_RequeuesForRetry()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(KubernetesJobBatchComputeBackend.BackendId);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsRetry = true });
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = "provider-failed",
                PercentComplete = 80,
                Message = "Pod OOMKilled"
            });

        var retryPolicy = new JobRetryPolicy
        {
            MaxAttempts = 3,
            Strategy = BackoffStrategy.Fixed,
            BaseDelay = TimeSpan.FromSeconds(15),
            MaxDelay = TimeSpan.FromSeconds(15)
        };
        var job = CreateJobRecord(
            operationId: "job-remote-retry",
            status: ExecutionJobStatus.Running,
            backend: KubernetesJobBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            percentComplete: 80,
            currentPhase: "Attempt 1 failed") with
        {
            AttemptCount = 1,
            ProviderOperationId = "provider-failed",
            RetryPolicy = retryPolicy
        };

        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-remote-retry",
            GeoprocessingProgress.CreateForSubmittedJob("job-remote-retry", "plan-remote") with
            {
                WorkflowStatus = GeoprocessingWorkflowStatus.Running,
                CurrentStageStatus = GeoprocessingStageStatus.Pending,
                CurrentPhase = "Attempt 1 failed"
            });
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);
        var before = DateTimeOffset.UtcNow;

        await sut.ReconcileExecutionJobAsync("job-remote-retry");

        var stored = await jobStore.GetAsync("job-remote-retry");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued);
        stored.AttemptCount.Should().Be(1, "requeue preserves completed-attempt count until the next submission starts");
        stored.ProviderOperationId.Should().BeNull();
        stored.PercentComplete.Should().BeNull();
        stored.ErrorMessage.Should().BeNull();
        stored.CurrentPhase.Should().Be("Retrying (attempt 2/3)");
        stored.NextRetryAt.Should().NotBeNull();
        stored.NextRetryAt!.Value.Should().BeCloseTo(before.AddSeconds(15), TimeSpan.FromSeconds(3));

        await backend.Received(1).ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-remote-retry");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Pending);
        progress.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task ReconcileExecutionJob_QueuedRemoteRetryBeforeNextRetryAt_WaitsWithoutBackendCall()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(KubernetesJobBatchComputeBackend.BackendId);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);

        var nextRetryAt = DateTimeOffset.UtcNow.AddMinutes(1);
        var job = CreateJobRecord(
            operationId: "job-remote-wait",
            status: ExecutionJobStatus.Queued,
            backend: KubernetesJobBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            currentPhase: "Retrying (attempt 2/3)") with
        {
            AttemptCount = 1,
            NextRetryAt = nextRetryAt
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-remote-wait");

        var stored = await jobStore.GetAsync("job-remote-wait");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued);
        stored.NextRetryAt.Should().Be(nextRetryAt);

        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileExecutionJob_QueuedRemoteRetryWhenDue_StartsNextAttemptAndClearsRetryMarker()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(KubernetesJobBatchComputeBackend.BackendId);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "provider-attempt-2",
                Message = "Submitted retry attempt"
            });

        var job = CreateJobRecord(
            operationId: "job-remote-due",
            status: ExecutionJobStatus.Queued,
            backend: KubernetesJobBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            currentPhase: "Retrying (attempt 2/3)") with
        {
            AttemptCount = 1,
            NextRetryAt = DateTimeOffset.UtcNow.AddSeconds(-5)
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-remote-due");

        await backend.Received(1).StartAsync(
            Arg.Is<ExecutionJobRecord>(record =>
                record.Status == ExecutionJobStatus.Provisioning &&
                record.AttemptCount == 1 &&
                record.NextRetryAt == job.NextRetryAt),
            Arg.Any<CancellationToken>());

        var stored = await jobStore.GetAsync("job-remote-due");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Provisioning);
        stored.AttemptCount.Should().Be(2);
        stored.ProviderOperationId.Should().Be("provider-attempt-2");
        stored.CurrentPhase.Should().Be("Submitted retry attempt");
        stored.NextRetryAt.Should().BeNull();
    }

    [Fact]
    public async Task ReconcileExecutionJob_RemoteProvisioningJob_ObservesInsteadOfRestarting()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "provider-mid-submit",
                PercentComplete = 0,
                Message = "Starting up"
            });

        var job = CreateJobRecord(
            operationId: "job-provisioning",
            status: ExecutionJobStatus.Provisioning,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-provisioning");

        await backend.Received(1).ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var stored = await jobStore.GetAsync("job-provisioning");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [Fact]
    public async Task ReconcileExecutionJob_StartJobAsync_IncrementsAttemptCount()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                Message = "Queued on provider"
            });

        var job = CreateJobRecord(
            operationId: "job-start-attempt",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-start-attempt");

        var stored = await jobStore.GetAsync("job-start-attempt");
        stored.Should().NotBeNull();
        stored!.AttemptCount.Should().Be(1);
        stored.CurrentPhase.Should().Be("Queued on provider");
    }

    [Fact]
    public async Task ReconcileExecutionJob_LocalCancellationRequested_DoesNotSynthesizeTerminalState()
    {
        var notifier = Substitute.For<IJobCancellationNotifier>();
        notifier.Cancel("job-local-cancel").Returns(true);
        var progressStore = new InMemoryProgressStore();
        var workerProgress = GeoprocessingProgress.CreateForSubmittedJob("job-local-cancel", "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Running,
            CurrentStageStatus = GeoprocessingStageStatus.Pending
        };
        await progressStore.SetProgressAsync("job-local-cancel", workerProgress);
        var backend = new LocalBatchComputeBackend(progressStore, [notifier]);

        var job = CreateJobRecord(
            operationId: "job-local-cancel",
            status: ExecutionJobStatus.Running,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            currentPhase: "Executing") with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-local-cancel");

        var stored = await jobStore.GetAsync("job-local-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Running,
            "the worker owns the terminal state transition, not the reconciler");
    }

    [Fact]
    public async Task ReconcileExecutionJob_QueuedWithCancellationRequested_CancelledWithoutStarting()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);

        var job = CreateJobRecord(
            operationId: "job-queued-cancel",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-queued-cancel",
            GeoprocessingProgress.CreateForSubmittedJob("job-queued-cancel", "plan-cancel"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-queued-cancel");

        var stored = await jobStore.GetAsync("job-queued-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Cancelled,
            "queued jobs with CancellationRequestedAt must not be started");
        stored.CompletedAt.Should().NotBeNull();

        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-queued-cancel");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Cancelled);
    }

    [Fact]
    public async Task ReconcileExecutionJob_QueuedRemoteWithCancelAndProviderMarker_CancelsViaBackend()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = "provider-cancel-queued",
                Message = "Cancelled by backend"
            });

        var job = CreateJobRecord(
            operationId: "job-queued-remote-cancel",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "provider-cancel-queued",
            AttemptCount = 1,
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-queued-remote-cancel",
            GeoprocessingProgress.CreateForSubmittedJob("job-queued-remote-cancel", "plan-cancel"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-queued-remote-cancel");

        var stored = await jobStore.GetAsync("job-queued-remote-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Cancelled,
            "queued remote jobs with CancellationRequestedAt and a provider marker must cancel via backend, not observe");
        stored.CompletedAt.Should().NotBeNull();

        await backend.Received(1).CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().ObserveAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-queued-remote-cancel");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Cancelled);
    }

    [Fact]
    public async Task ReconcileExecutionJob_QueuedRemoteCancelWithoutObservationChange_PreservesUpdatedAt()
    {
        const string providerOperationId = "provider-cancel-queued";
        const string phase = "Azure Batch termination requested for job 'provider-cancel-queued'; Azure Batch job 'provider-cancel-queued' has not yet registered with the scheduler.";
        var originalUpdatedAt = DateTimeOffset.UtcNow - AzureBatchComputeBackend.MissingRegistrationGracePeriod - TimeSpan.FromSeconds(5);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(AzureBatchComputeBackend.BackendIdentifier);
        backend.TargetKind.Returns(BatchComputeTargetKind.AzureBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = providerOperationId,
                Message = phase
            });

        var job = CreateJobRecord(
            operationId: "job-queued-azure-cancel",
            status: ExecutionJobStatus.Queued,
            backend: AzureBatchComputeBackend.BackendIdentifier,
            targetKind: BatchComputeTargetKind.AzureBatch,
            currentPhase: phase) with
        {
            ProviderOperationId = providerOperationId,
            AttemptCount = 1,
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            UpdatedAt = originalUpdatedAt
        };
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-queued-azure-cancel");

        var stored = await jobStore.GetAsync("job-queued-azure-cancel");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Queued);
        stored.UpdatedAt.Should().Be(originalUpdatedAt,
            "identical cancel observations must not refresh the missing-registration grace window");

        await backend.Received(1).CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_TransientTimeoutWhileObserving_LeavesTheRunningJobAlone()
    {
        // A store timeout during a sweep used to stamp a healthy, heartbeating
        // Batch import terminal Failed, so its worker lost the execution lease 30 s in.
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("Timeout awaiting response"));
        var job = CreateJobRecord("job-store-timeout", ExecutionJobStatus.Running, "aws-batch", BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(jobStore, [backend], new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance);

        var act = () => sut.ReconcileExecutionJobAsync("job-store-timeout");
        await act.Should().ThrowAsync<TimeoutException>();

        var stored = (await jobStore.GetAsync("job-store-timeout"))!;
        stored.Status.Should().Be(ExecutionJobStatus.Running);
        stored.CompletedAt.Should().BeNull();
        stored.ErrorMessage.Should().BeNull();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_ProgressStoreFallbackOutage_LeavesTheRunningJobAlone()
    {
        // The progress store answers with its own unavailable-state exception, not a Redis one,
        // until its recovery probe; later sweeps must stay non-terminal too.
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Honua.Infrastructure.Progress.DistributedProgressStateUnavailableException(
                "Distributed import progress state is unavailable while attempting to read progress."));
        var job = CreateJobRecord("job-progress-outage", ExecutionJobStatus.Running, "aws-batch", BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var sut = new ExecutionJobReconciler(jobStore, [backend], new InMemoryProgressStore(),
            NullLogger<ExecutionJobReconciler>.Instance);

        var act = () => sut.ReconcileExecutionJobAsync("job-progress-outage");
        await act.Should().ThrowAsync<InvalidOperationException>();

        (await jobStore.GetAsync("job-progress-outage"))!.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [Fact]
    public async Task ReconcileExecutionJob_ExceptionDuringReconciliation_BridgesProgressOnFailure()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("backend exploded"));

        var job = CreateJobRecord(
            operationId: "job-exception",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-exception",
            GeoprocessingProgress.CreateForSubmittedJob("job-exception", "plan-exception"));
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        var act = () => sut.ReconcileExecutionJobAsync("job-exception");
        await act.Should().ThrowAsync<InvalidOperationException>();

        var stored = await jobStore.GetAsync("job-exception");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Failed);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-exception");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed);
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Failed);
    }

    [Fact]
    public async Task ReconcileExecutionJob_CasConflict_DoesNotOverwriteConcurrentWrite()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                PercentComplete = 50,
                Message = "Processing"
            });

        var job = CreateJobRecord(
            operationId: "job-cas",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        jobStore.RenewLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        jobStore.GetAsync("job-cas", Arg.Any<CancellationToken>())
            .Returns(job);
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-cas");

        await jobStore.DidNotReceive().SetAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cas");
        progress.Should().BeNull();
    }

    [Fact]
    public async Task BridgeTerminalSubmissionProgress_TerminalJob_UpdatesGeoprocessingProgress()
    {
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-terminal", "plan-terminal");
        await progressStore.SetProgressAsync("job-terminal", initialProgress);

        var terminalJob = CreateJobRecord(
            operationId: "job-terminal",
            status: ExecutionJobStatus.Failed,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            currentPhase: "Backend rejected the request") with
        {
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Backend rejected the request"
        };

        await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
            progressStore, terminalJob, TimeSpan.FromDays(7));

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-terminal");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed);
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Failed);
        progress.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task TryRollbackCreatedJob_ProvisioningJob_RollsBackToFailed()
    {
        var job = CreateJobRecord(
            operationId: "job-provisioning-rollback",
            status: ExecutionJobStatus.Provisioning,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);

        await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
            jobStore, "job-provisioning-rollback");

        var stored = await jobStore.GetAsync("job-provisioning-rollback");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Failed,
            "Provisioning jobs that failed mid-submission must be rolled back");
        stored.ErrorMessage.Should().Be(ExecutionJobSubmissionHelper.SubmissionFailureMessage);
    }

    [Fact]
    public async Task TryRollbackCreatedJob_WithProgressStore_BridgesProgressToFailed()
    {
        var job = CreateJobRecord(
            operationId: "job-rollback-progress",
            status: ExecutionJobStatus.Provisioning,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-rollback-progress", "plan-rollback");
        await progressStore.SetProgressAsync("job-rollback-progress", initialProgress);

        await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
            jobStore, "job-rollback-progress",
            progressStore: progressStore,
            progressRetention: TimeSpan.FromDays(7));

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-rollback-progress");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed,
            "Rollback must bridge progress to Failed to prevent zombie active operations");
        progress.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Failed);
        progress.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task TryRollbackCreatedJob_WithCustomMessage_RecordsActualFailure()
    {
        var job = CreateJobRecord(
            operationId: "job-custom-msg",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);

        await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
            jobStore, "job-custom-msg",
            failureMessage: "Submission failed: Backend connection refused");

        var stored = await jobStore.GetAsync("job-custom-msg");
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(ExecutionJobStatus.Failed);
        stored.ErrorMessage.Should().Be("Submission failed: Backend connection refused");
    }

    [Fact]
    public async Task TryRollbackCreatedJob_LostCas_DoesNotBridgeProgress()
    {
        var job = CreateJobRecord(
            operationId: "job-cas-lost",
            status: ExecutionJobStatus.Provisioning,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new CasRejectingJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-cas-lost", "plan-cas");
        await progressStore.SetProgressAsync("job-cas-lost", initialProgress);

        await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
            jobStore, "job-cas-lost",
            progressStore: progressStore,
            progressRetention: TimeSpan.FromDays(7));

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cas-lost");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution,
            "Progress must not flip to Failed when the durable rollback lost the CAS race");
    }

    [Fact]
    public async Task BridgeTerminalSubmissionProgress_NonTerminalJob_DoesNotModifyProgress()
    {
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-running", "plan-running");
        await progressStore.SetProgressAsync("job-running", initialProgress);

        var runningJob = CreateJobRecord(
            operationId: "job-running",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
            progressStore, runningJob, TimeSpan.FromDays(7));

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-running");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_ProvisioningCasConflict_TerminalCurrent_BridgesProgress()
    {
        var terminalJob = CreateJobRecord(
            operationId: "job-cas-prov",
            status: ExecutionJobStatus.Cancelled,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Cancelled externally"
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        jobStore.GetAsync("job-cas-prov", Arg.Any<CancellationToken>())
            .Returns(terminalJob);

        var backend = Substitute.For<IBatchComputeBackend>();
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-cas-prov", "plan-cas-prov");
        await progressStore.SetProgressAsync("job-cas-prov", initialProgress);

        var queuedJob = CreateJobRecord(
            operationId: "job-cas-prov",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cas-prov");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Cancelled,
            "CAS conflict with terminal current record must bridge progress");
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_PostStartCasConflict_TerminalCurrent_BridgesProgress()
    {
        var terminalJob = CreateJobRecord(
            operationId: "job-cas-post",
            status: ExecutionJobStatus.Failed,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Failed externally"
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true, false);
        jobStore.GetAsync("job-cas-post", Arg.Any<CancellationToken>())
            .Returns(terminalJob);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Running,
                Message = "Started"
            });

        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-cas-post", "plan-cas-post");
        await progressStore.SetProgressAsync("job-cas-post", initialProgress);

        var queuedJob = CreateJobRecord(
            operationId: "job-cas-post",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cas-post");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed,
            "Post-start CAS conflict with terminal current record must bridge progress");
        progress.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_CasConflict_NonTerminalCurrent_DoesNotBridgeProgress()
    {
        var runningJob = CreateJobRecord(
            operationId: "job-cas-nt",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        jobStore.GetAsync("job-cas-nt", Arg.Any<CancellationToken>())
            .Returns(runningJob);

        var backend = Substitute.For<IBatchComputeBackend>();
        var progressStore = new InMemoryProgressStore();
        var initialProgress = GeoprocessingProgress.CreateForSubmittedJob("job-cas-nt", "plan-cas-nt");
        await progressStore.SetProgressAsync("job-cas-nt", initialProgress);

        var queuedJob = CreateJobRecord(
            operationId: "job-cas-nt",
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-cas-nt");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution,
            "CAS conflict with non-terminal record must not modify progress");
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_PostStartCasConflict_NonTerminalCurrent_MergesResolvedProvenance()
    {
        // Winner is a concurrent cancellation request: Queued + CancellationRequestedAt
        // set, no provider marker. Without the merge-on-conflict loop the pinned namespace
        // and ProviderOperationId would be dropped, so a later cancel would re-resolve
        // namespace from mutable defaults or misclassify the record as pre-submission and
        // orphan the already-created Kubernetes Job.
        var cancellationRequestedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var winnerRecord = CreateJobRecord(
            operationId: "job-cas-merge",
            status: ExecutionJobStatus.Queued,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            CancellationRequestedAt = cancellationRequestedAt
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        var setCallCount = 0;
        ExecutionJobRecord? lastPersisted = null;
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                setCallCount++;
                var record = (ExecutionJobRecord)call[0];
                // 1st call: Provisioning transition â†’ succeed.
                // 2nd call: Post-start update â†’ simulated CAS conflict (winner raced in).
                // 3rd call: Merge-provenance CAS over the fetched winner â†’ succeed.
                if (setCallCount == 2)
                {
                    return false;
                }

                lastPersisted = record;
                return true;
            });
        jobStore.GetAsync("job-cas-merge", Arg.Any<CancellationToken>())
            .Returns(winnerRecord);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "k8s-uid-1",
                Message = "Started",
                ResolvedParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["k8s.namespace"] = "pinned-ns"
                }
            });

        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-cas-merge",
            GeoprocessingProgress.CreateForSubmittedJob("job-cas-merge", "plan-cas-merge"));

        var queuedJob = CreateJobRecord(
            operationId: "job-cas-merge",
            status: ExecutionJobStatus.Queued,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob);

        var result = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        setCallCount.Should().Be(3,
            "the helper must re-CAS with merged submission provenance after the post-start conflict");
        lastPersisted.Should().NotBeNull();
        lastPersisted!.Spec.Parameters.Should().ContainKey("k8s.namespace");
        lastPersisted.Spec.Parameters["k8s.namespace"].Should().Be("pinned-ns",
            "the resolved Kubernetes namespace must be pinned onto the winning record");
        lastPersisted.ProviderOperationId.Should().Be("k8s-uid-1",
            "the provider-side job identifier must survive the CAS conflict so observe/cancel/retry target the right Job");
        lastPersisted.CancellationRequestedAt.Should().Be(cancellationRequestedAt,
            "the winner's cancellation-request stamp must not be overwritten by the merge");
        lastPersisted.Status.Should().Be(ExecutionJobStatus.Queued,
            "the merge must not clobber the winner's status field");
        lastPersisted.AttemptCount.Should().Be(1,
            "AttemptCount must be advanced to the submitted value so later observe/cancel target the same Job the adapter just created");
        lastPersisted.NextRetryAt.Should().BeNull(
            "NextRetryAt must be cleared once the retry has been dispatched");

        result.Spec.Parameters["k8s.namespace"].Should().Be("pinned-ns");
        result.ProviderOperationId.Should().Be("k8s-uid-1");
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_PostStartCasConflict_RetryAttempt_PersistsAttemptCountSoObserveTargetsNewJob()
    {
        // Scenario: a retry has been requeued (AttemptCount=1, NextRetryAt scheduled).
        // The reconciler dispatches the retry; the Kubernetes adapter creates a fresh
        // "...-a2" Job. Before the post-start CAS fires, a concurrent cancellation-
        // request writer stamps the record, winning the CAS. The merge helper must
        // still advance AttemptCount (1â†’2) and clear NextRetryAt on the winner,
        // otherwise the Kubernetes adapter's ResolveCoordinates would resolve the Job
        // name against the stale AttemptCount=1 and target the prior attempt's Job
        // (which no longer exists) instead of the "...-a2" Job it just created.
        var cancellationRequestedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var retryScheduledAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var winnerRecord = CreateJobRecord(
            operationId: "job-retry-cas",
            status: ExecutionJobStatus.Queued,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1,
            NextRetryAt = retryScheduledAt,
            CancellationRequestedAt = cancellationRequestedAt
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        var setCallCount = 0;
        ExecutionJobRecord? lastPersisted = null;
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                setCallCount++;
                var record = (ExecutionJobRecord)call[0];
                if (setCallCount == 2)
                {
                    // Post-start CAS: simulated conflict (concurrent cancel stamp).
                    return false;
                }

                lastPersisted = record;
                return true;
            });
        jobStore.GetAsync("job-retry-cas", Arg.Any<CancellationToken>())
            .Returns(winnerRecord);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "k8s-uid-a2",
                Message = "Submitted Kubernetes Job default/honua-job-retry-cas-a2.",
                ResolvedParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["k8s.namespace"] = "default"
                }
            });

        var progressStore = new InMemoryProgressStore();
        var retryJob = CreateJobRecord(
            operationId: "job-retry-cas",
            status: ExecutionJobStatus.Queued,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            AttemptCount = 1,
            NextRetryAt = retryScheduledAt
        };

        var result = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            retryJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        setCallCount.Should().Be(3,
            "the helper must re-CAS to carry the retry-attempt provenance forward");
        lastPersisted.Should().NotBeNull();
        lastPersisted!.AttemptCount.Should().Be(2,
            "the merged record must reflect the submitted attempt number so the Kubernetes adapter's ResolveCoordinates produces the '...-a2' Job name the retry Job was created under");
        lastPersisted.NextRetryAt.Should().BeNull(
            "NextRetryAt must be cleared once the retry has been dispatched; leaving it set would re-arm the retry scheduler against an already-live Job");
        lastPersisted.ProviderOperationId.Should().Be("k8s-uid-a2",
            "the retry attempt's provider id must survive the CAS conflict so observe/cancel route to the new Job");
        lastPersisted.CancellationRequestedAt.Should().Be(cancellationRequestedAt,
            "the winner's cancellation-request stamp must not be overwritten by the merge");
        lastPersisted.Status.Should().Be(ExecutionJobStatus.Queued,
            "the winner's status field wins; the reconciler will transition from there");

        // Sanity: the Kubernetes adapter must derive the same "...-a2" Job name from
        // the merged record so the next observe/cancel hop targets the Job just created.
        KubernetesJobBatchComputeBackend.BuildJobName(result.OperationId, Math.Max(result.AttemptCount, 1))
            .Should().Be("honua-job-retry-cas-a2");
        result.AttemptCount.Should().Be(2);
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_PostStartCasConflict_ExistingPinOnWinner_SkipsRedundantMerge()
    {
        // If the winner already carries a pinned namespace, provider id, and the
        // submitted AttemptCount (e.g., a concurrent reconciler re-observed the same
        // adapter), the helper must not churn an extra CAS write just to re-stamp
        // identical provenance.
        var alreadyPinnedWinner = CreateJobRecord(
            operationId: "job-cas-nochange",
            status: ExecutionJobStatus.Running,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob) with
        {
            ProviderOperationId = "k8s-uid-1",
            AttemptCount = 1,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "honua-kubernetes-job",
                WorkloadId = "plan-remote",
                WorkloadName = "Geoprocessing",
                Parameters = new Dictionary<string, string>
                {
                    [ExecutionJobParameterKeys.GeoprocessingPlanId] = "plan-remote",
                    ["k8s.namespace"] = "pinned-ns"
                }
            }
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        var setCallCount = 0;
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                setCallCount++;
                return setCallCount != 2;
            });
        jobStore.GetAsync("job-cas-nochange", Arg.Any<CancellationToken>())
            .Returns(alreadyPinnedWinner);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "k8s-uid-1",
                Message = "Started",
                ResolvedParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["k8s.namespace"] = "pinned-ns"
                }
            });

        var progressStore = new InMemoryProgressStore();
        var queuedJob = CreateJobRecord(
            operationId: "job-cas-nochange",
            status: ExecutionJobStatus.Queued,
            backend: "honua-kubernetes-job",
            targetKind: BatchComputeTargetKind.KubernetesJob);

        var result = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        setCallCount.Should().Be(2,
            "when the winner already matches the resolved provenance, no redundant CAS write should fire");
        result.Spec.Parameters["k8s.namespace"].Should().Be("pinned-ns");
        result.ProviderOperationId.Should().Be("k8s-uid-1");
    }

    [Fact]
    public async Task StartOnRemoteBackendAsync_FailedSubmission_PersistsErrorMessageAndProgress()
    {
        var jobStore = new InMemoryExecutionJobStore(
            CreateJobRecord(
                operationId: "job-submit-fail",
                status: ExecutionJobStatus.Queued,
                backend: "aws-batch",
                targetKind: BatchComputeTargetKind.AwsBatch));
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(
            "job-submit-fail",
            GeoprocessingProgress.CreateForSubmittedJob("job-submit-fail", "plan-submit-fail"));

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = "provider-submit-fail",
                Message = "Backend rejected submission"
            });

        var queuedJob = await jobStore.GetAsync("job-submit-fail", CancellationToken.None);

        var updated = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queuedJob!, backend, jobStore, progressStore, TimeSpan.FromDays(7), null, CancellationToken.None);

        updated.Status.Should().Be(ExecutionJobStatus.Failed);
        updated.ProviderOperationId.Should().Be("provider-submit-fail");
        updated.ErrorMessage.Should().Be("Backend rejected submission",
            "terminal submission failures must retain the backend error for job and progress projections");

        var stored = await jobStore.GetAsync("job-submit-fail", CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.ErrorMessage.Should().Be("Backend rejected submission");

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>("job-submit-fail");
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Failed);
        progress.ErrorMessage.Should().Be("Backend rejected submission");
    }

    [Fact]
    public void BuildProgress_NonterminalJobOverStaleTerminalProgress_ClearsTerminalMetadata()
    {
        var now = DateTimeOffset.UtcNow;
        var staleCompletedAt = now.AddMinutes(-2);
        var existing = GeoprocessingProgress.CreateForSubmittedJob("job-stale-terminal", "plan-stale") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Failed,
            CurrentStageStatus = GeoprocessingStageStatus.Failed,
            ErrorMessage = "Prior attempt failed",
            CompletedAt = staleCompletedAt,
            StepsCompleted = 10,
            TotalSteps = 10
        };

        var runningJob = CreateJobRecord(
            operationId: "job-stale-terminal",
            status: ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch,
            currentPhase: "Running") with
        {
            CompletedAt = null,
            ErrorMessage = null
        };

        var bridged = ExecutionJobReconciler.BuildProgress(runningJob, existing);

        bridged.Should().NotBeNull();
        bridged!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.Running);
        bridged.CurrentStageStatus.Should().Be(GeoprocessingStageStatus.Pending);
        bridged.ErrorMessage.Should().BeNull(
            "nonterminal job observation must clear stale terminal error text");
        bridged.CompletedAt.Should().BeNull(
            "nonterminal job observation must clear stale terminal completion timestamp");
        bridged.StepsCompleted.Should().Be(0,
            "nonterminal job observation over a stale Completed projection must reset step counters so PercentComplete does not report 100%");
        bridged.TotalSteps.Should().Be(10,
            "TotalSteps (plan shape) should remain so the caller sees the same denominator");
    }

    [Fact]
    public async Task ReconcileExecutionJob_StartJobAsync_ProvisioningCasConflict_DoesNotCallBackendStart()
    {
        var operationId = "job-provisioning-cas";
        var queuedJob = CreateJobRecord(
            operationId: operationId,
            status: ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        var concurrentCancelledJob = queuedJob with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(operationId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        jobStore.RenewLeaseAsync(operationId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        jobStore.GetAsync(operationId, Arg.Any<CancellationToken>())
            .Returns(queuedJob, concurrentCancelledJob);
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);

        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [backend],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync(operationId);

        await backend.DidNotReceive().StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileExecutionJob_EmitsReconcileCycleAndTransitionMetrics()
    {
        // Transition/cycle metrics are wired so dashboards and alerts can observe the
        // execution-job lifecycle. Reconcile-cycle counts every accepted lease; transition
        // counts each persisted status change (e.g., Queued -> Failed for missing backend).
        var cycles = new List<long>();
        var cycleTags = new List<(string? JobKind, string? Outcome)>();
        var transitions = new List<(long Value, string? Status, string? PreviousStatus)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name != HonuaTelemetry.ServiceName)
                {
                    return;
                }

                if (instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionReconcileCycles
                    || instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionJobTransitions)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionReconcileCycles)
            {
                lock (cycles)
                {
                    cycles.Add(measurement);
                }

                string? jobKind = null;
                string? outcome = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == ControlPlaneTelemetry.Tags.ExecutionJobKind)
                    {
                        jobKind = tag.Value as string;
                    }
                    else if (tag.Key == ControlPlaneTelemetry.Tags.ExecutionReconcileOutcome)
                    {
                        outcome = tag.Value as string;
                    }
                }

                lock (cycleTags)
                {
                    cycleTags.Add((jobKind, outcome));
                }
            }
            else if (instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionJobTransitions)
            {
                string? status = null;
                string? previous = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "honua.controlplane.execution.status")
                    {
                        status = tag.Value as string;
                    }
                    else if (tag.Key == "honua.controlplane.execution.previous_status")
                    {
                        previous = tag.Value as string;
                    }
                }

                lock (transitions)
                {
                    transitions.Add((measurement, status, previous));
                }
            }
        });
        listener.Start();

        var job = CreateJobRecord(
            operationId: "job-metrics",
            status: ExecutionJobStatus.Queued,
            backend: "missing-backend",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var jobStore = new InMemoryExecutionJobStore(job);
        var progressStore = new InMemoryProgressStore();
        var sut = new ExecutionJobReconciler(
            jobStore,
            Array.Empty<IBatchComputeBackend>(),
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance);

        await sut.ReconcileExecutionJobAsync("job-metrics");

        cycles.Sum().Should().BeGreaterOrEqualTo(1, "every accepted lease bumps the reconcile-cycle counter");
        transitions.Should().Contain(t =>
            t.Value == 1 && t.PreviousStatus == nameof(ExecutionJobStatus.Queued) && t.Status == nameof(ExecutionJobStatus.Failed),
            "missing-backend path persists Queued -> Failed and must emit a transition sample");

        // The reconcile-cycle counter must carry job-kind and outcome tags so it
        // can be sliced instead of only totaled. This run hits the missing-backend branch.
        cycleTags.Should().Contain(
            t => t.JobKind == nameof(ExecutionJobKind.Geoprocessing) && t.Outcome == "backend_missing",
            "the missing-backend reconcile path must be tagged with the job kind and a backend_missing outcome");
    }

    private static ExecutionJobRecord CreateJobRecord(
        string operationId,
        ExecutionJobStatus status,
        string backend,
        BatchComputeTargetKind targetKind,
        double? percentComplete = null,
        string? currentPhase = null) => new()
        {
            OperationId = operationId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            PercentComplete = percentComplete,
            CurrentPhase = currentPhase,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = targetKind,
                Backend = backend,
                WorkloadId = "plan-remote",
                WorkloadName = "Geoprocessing",
                Parameters = new Dictionary<string, string>
                {
                    [ExecutionJobParameterKeys.GeoprocessingPlanId] = "plan-remote"
                }
            }
        };

    private sealed record MeasurementSample(long Value, KeyValuePair<string, object?>[] Tags);

    private static MeterListener CreateTransitionListener(List<MeasurementSample> samples)
    {
        // Bind to the production counter instance so this listener cannot drift from the
        // instrument name registered by ControlPlaneTelemetry.
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == HonuaTelemetry.ServiceName
                    && instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionJobTransitions)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            lock (samples)
            {
                samples.Add(new MeasurementSample(measurement, tags.ToArray()));
            }
        });
        listener.Start();
        return listener;
    }

    private static string? GetTagString(KeyValuePair<string, object?>[] tags, string name)
        => tags.FirstOrDefault(tag => tag.Key == name).Value?.ToString();

    private sealed class RecordingTerminalCallback : IJobTerminalCallback
    {
        public List<(ExecutionJobRecord Job, CancellationToken Token)> Calls { get; } = [];

        public ValueTask OnTerminalAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
        {
            Calls.Add((job, cancellationToken));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryExecutionJobStore(params ExecutionJobRecord[] jobs) : IExecutionJobStore
    {
        private readonly Dictionary<string, ExecutionJobRecord> _jobs = jobs.ToDictionary(job => job.OperationId, StringComparer.Ordinal);

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TryCreateAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (_jobs.ContainsKey(operation.OperationId))
            {
                return Task.FromResult(false);
            }

            _jobs[operation.OperationId] = operation;
            return Task.FromResult(true);
        }

        public Queue<Func<Task>> ActionsAfterReads { get; } = new();

        public async Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
        {
            var job = _jobs.TryGetValue(operationId, out var stored) ? stored : null;
            if (ActionsAfterReads.TryDequeue(out var afterRead))
            {
                await afterRead();
            }

            return job;
        }

        public Task SetAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _jobs[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _jobs[job.OperationId] = job;
            return Task.FromResult(true);
        }

        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new ExecutionJobPage
            {
                Items = _jobs.Values
                    .Where(job => query.Statuses.Count == 0 || query.Statuses.Contains(job.Status))
                    .Where(job => !query.Kind.HasValue || job.Spec.Kind == query.Kind.Value)
                    .OrderByDescending(job => job.CreatedAt)
                    .Take(query.Limit)
                    .ToArray()
            });

        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default)
        {
            var jobs = _jobs.Values
                .Where(job => !kind.HasValue || job.Spec.Kind == kind.Value)
                .ToArray();
            return Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(jobs);
        }
    }

    private sealed class CasRejectingJobStore(params ExecutionJobRecord[] jobs) : IExecutionJobStore
    {
        private readonly Dictionary<string, ExecutionJobRecord> _jobs = jobs.ToDictionary(job => job.OperationId, StringComparer.Ordinal);

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<bool> TryCreateAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_jobs.TryGetValue(operationId, out var job) ? job : null);
        public Task SetAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _jobs[operation.OperationId] = operation;
            return Task.CompletedTask;
        }
        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new ExecutionJobPage
            {
                Items = _jobs.Values
                    .OrderByDescending(job => job.CreatedAt)
                    .Take(query.Limit)
                    .ToArray()
            });
        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(_jobs.Values.ToArray());
    }

    private sealed class InMemoryProgressStore : IUniversalProgressStore
    {
        private readonly Dictionary<string, IOperationProgress> _progress = new(StringComparer.Ordinal);

        public Task SetProgressAsync(string operationId, IOperationProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _progress[operationId] = progress;
            return Task.CompletedTask;
        }

        public Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
        {
            if (!_progress.TryGetValue(write.OperationId, out var current))
            {
                return Task.FromResult(ProgressCompareAndSetResult.NotFound);
            }

            if (current.Status != expectedStatus)
            {
                return Task.FromResult(ProgressCompareAndSetResult.StatusMismatch(current));
            }

            _progress[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<ProgressCompareAndSetResult> TryReplaceProgressAsync(OperationProgressWrite write, IOperationProgress? expectedProgress, CancellationToken cancellationToken = default)
        {
            _progress.TryGetValue(write.OperationId, out var current);
            if (!Equals(current, expectedProgress))
            {
                return Task.FromResult(current is null ? ProgressCompareAndSetResult.NotFound : ProgressCompareAndSetResult.StatusMismatch(current));
            }

            _progress[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult(_progress.TryGetValue(operationId, out var progress) ? progress as TProgress : null);

        public Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_progress.TryGetValue(operationId, out var progress) ? progress : null);

        public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _progress.Remove(operationId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(OperationType? operationType = null, CancellationToken cancellationToken = default)
        {
            var ids = _progress
                .Where(pair => !operationType.HasValue || pair.Value.Type == operationType.Value)
                .Select(pair => pair.Key)
                .ToArray();
            return Task.FromResult<IReadOnlyList<string>>(ids);
        }

        public Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(OperationType operationType, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
        {
            var operations = _progress.Values
                .Where(progress => progress.Type == operationType)
                .OfType<TProgress>()
                .ToArray();
            return Task.FromResult<IReadOnlyList<TProgress>>(operations);
        }
    }
}
