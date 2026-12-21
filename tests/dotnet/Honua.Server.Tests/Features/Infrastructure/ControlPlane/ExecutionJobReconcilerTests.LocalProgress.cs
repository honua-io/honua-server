// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.ControlPlane;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ExecutionJobReconcilerTests
{
    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_ClaimedLocalRetry_StaleTerminalProgress_KeepsAttemptRunning()
    {
        const string operationId = "job-local-claimed-retry";
        var jobStore = new InMemoryExecutionJobStore(ClaimedLocalJob(operationId, "Running"));
        var progressStore = new InMemoryProgressStore();
        var previousAttemptProgress = GeoprocessingProgress.CreateForSubmittedJob(operationId, "plan-local") with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Failed,
            CurrentStageStatus = GeoprocessingStageStatus.Failed,
            ErrorMessage = "Previous attempt failed"
        };
        await progressStore.SetProgressAsync(operationId, previousAttemptProgress);
        var callback = new RecordingTerminalCallback();
        var sut = new ExecutionJobReconciler(
            jobStore,
            [LocalBackend(progressStore)],
            progressStore,
            NullLogger<ExecutionJobReconciler>.Instance,
            terminalCallbacks: [callback]);

        await sut.ReconcileExecutionJobAsync(operationId);

        var stored = await jobStore.GetAsync(operationId);
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
        stored.ErrorMessage.Should().BeNull();
        callback.Calls.Should().BeEmpty();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileExecutionJob_LocalWorkerReportsProgressOnRecord_KeepsRecordAndProjectsItOntoProgress()
    {
        const string operationId = "job-local-reporting";
        var jobStore = new InMemoryExecutionJobStore(
            ClaimedLocalJob(operationId, "Streaming layer features") with { PercentComplete = 20 });
        var progressStore = new InMemoryProgressStore();
        await progressStore.SetProgressAsync(operationId, GeoprocessingProgress.CreateForSubmittedJob(operationId, "plan-local"));
        var sut = LocalReconciler(jobStore, progressStore);

        await sut.ReconcileExecutionJobAsync(operationId);
        var reported = (await jobStore.GetAsync(operationId))! with { PercentComplete = 80, CurrentPhase = "Writing results" };
        await jobStore.TrySetAsync(reported);
        await sut.ReconcileExecutionJobAsync(operationId);

        var stored = await jobStore.GetAsync(operationId);
        stored!.Status.Should().Be(ExecutionJobStatus.Running);
        stored.PercentComplete.Should().Be(80);
        stored.CurrentPhase.Should().Be("Writing results");
        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(operationId);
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
        var running = ClaimedLocalJob(operationId, "Writing results") with { PercentComplete = 90, ProviderOperationId = operationId };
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
            var succeeded = running with { Status = ExecutionJobStatus.Succeeded, PercentComplete = 100, CompletedAt = completedAt, UpdatedAt = completedAt };
            await jobStore.SetAsync(succeeded);
            await progressStore.SetProgressAsync(operationId, completedProgress);
        });

        await LocalReconciler(jobStore, progressStore).ReconcileExecutionJobAsync(operationId);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(operationId);
        progress.Should().Be(completedProgress);
    }

    private static ExecutionJobRecord ClaimedLocalJob(string operationId, string currentPhase)
        => CreateJobRecord(
            operationId: operationId,
            status: ExecutionJobStatus.Running,
            backend: LocalBatchComputeBackend.BackendId,
            targetKind: BatchComputeTargetKind.KubernetesJob,
            currentPhase: currentPhase) with
        {
            AttemptCount = 1,
            ClaimedBy = "worker-a",
            ClaimedAt = DateTimeOffset.UtcNow
        };

    private static LocalBatchComputeBackend LocalBackend(InMemoryProgressStore progressStore)
        => new(progressStore, [Substitute.For<IJobCancellationNotifier>()]);

    private static ExecutionJobReconciler LocalReconciler(InMemoryExecutionJobStore jobStore, InMemoryProgressStore progressStore)
        => new(jobStore, [LocalBackend(progressStore)], progressStore, NullLogger<ExecutionJobReconciler>.Instance);
}
