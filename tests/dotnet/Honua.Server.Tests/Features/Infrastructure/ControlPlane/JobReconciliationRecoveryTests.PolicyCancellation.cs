// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobReconciliationRecoveryTests
{
    [UnitTest]
    public async Task TimedOutJob_AnotherWriterSettlesDuringTheProviderCancel_KeepsTheTimeoutFailure()
    {
        var job = CreateTimedOutJob("job-timeout-race");
        var (store, getPersisted) = CreateJobStore(job);
        var backend = CreateCancellingBackend(ExecutionJobStatus.Running);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var concurrent = (await store.GetAsync(job.OperationId))!;
            var cancelled = new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled };
            await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(store, (concurrent, cancelled));
            return cancelled;
        });
        using var sweep = CreateSweep(store, backend);

        await sweep.SweepActiveJobsAsync(CancellationToken.None);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
        getPersisted()!.ErrorMessage.Should().StartWith(ExecutionJobCancellationHelper.TimeoutErrorPrefix);
    }

    [UnitTest]
    public async Task TimedOutJob_ProviderStillQueuedPastTheCancelLimit_EndsFailed()
    {
        var job = CreateTimedOutJob("job-timeout-queued") with
        {
            Status = ExecutionJobStatus.Queued,
            CancellationRequestedAt = DateTimeOffset.UtcNow - ExecutionJobCancellationHelper.ProviderCancelRetryLimit - TimeSpan.FromMinutes(1),
            ErrorMessage = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}00:01:00."
        };
        var (store, getPersisted) = CreateJobStore(job);

        await new ExecutionJobReconciler(
                store, [CreateCancellingBackend(ExecutionJobStatus.Queued)], Substitute.For<IUniversalProgressStore>(),
                NullLogger<ExecutionJobReconciler>.Instance)
            .ReconcileExecutionJobAsync(job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTheory]
    [InlineData(ExecutionJobStatus.Cancelled)]
    [InlineData(ExecutionJobStatus.Succeeded)]
    public async Task TimedOutJob_ProviderFinishesTheCancelLater_EndsFailed(ExecutionJobStatus providerOutcome)
    {
        var job = CreateTimedOutJob("job-timeout-propagating");
        var (store, getPersisted) = CreateJobStore(job);
        using var sweep = CreateSweep(store, CreateCancellingBackend(ExecutionJobStatus.Running));

        await sweep.SweepActiveJobsAsync(CancellationToken.None);
        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Running);
        await new ExecutionJobReconciler(
                store, [CreateCancellingBackend(providerOutcome)], Substitute.For<IUniversalProgressStore>(),
                NullLogger<ExecutionJobReconciler>.Instance)
            .ReconcileExecutionJobAsync(job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
        getPersisted()!.ErrorMessage.Should().StartWith(ExecutionJobCancellationHelper.TimeoutErrorPrefix);
    }

    [UnitTest]
    public void MergeBackendCancelObservation_OperatorCancelsATimedOutJob_KeepsTheTimeoutFailure()
    {
        var error = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}00:01:00.";
        var job = CreateJob("job-timeout-operator", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = error
        };

        var merged = ExecutionJobCancellationHelper.MergeBackendCancelObservation(
            job, new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled }, DateTimeOffset.UtcNow);

        merged.Status.Should().Be(ExecutionJobStatus.Failed);
        merged.ErrorMessage.Should().Be(error);
    }

    [UnitTest]
    public void MergeBackendCancelObservation_LicenseExpired_DropsArtifactsAndProgress()
    {
        var job = CreateJob("job-license-expired", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = ExecutionJobCancellationHelper.LicenseExpiredError,
            ArtifactReferences = ["artifact-1"]
        };

        var merged = ExecutionJobCancellationHelper.MergeBackendCancelObservation(
            job, new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled, PercentComplete = 100 }, DateTimeOffset.UtcNow);

        merged.Status.Should().Be(ExecutionJobStatus.Failed);
        merged.ArtifactReferences.Should().BeEmpty();
        merged.PercentComplete.Should().BeNull();
    }

    [UnitTest]
    public async Task ExpiredLicenseJob_AlsoTimesOut_KeepsTheLicenseFailure()
    {
        var job = CreateTimedOutJob("job-license-then-timeout") with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = ExecutionJobCancellationHelper.LicenseExpiredError,
            ArtifactReferences = ["artifact-1"]
        };
        var (store, getPersisted) = CreateJobStore(job);
        using var sweep = CreateSweep(store, CreateCancellingBackend(ExecutionJobStatus.Cancelled));

        await sweep.SweepActiveJobsAsync(CancellationToken.None);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
        getPersisted()!.ErrorMessage.Should().Be(ExecutionJobCancellationHelper.LicenseExpiredError);
        getPersisted()!.ArtifactReferences.Should().BeEmpty();
    }

    [UnitTest]
    public async Task TimedOutJob_BackendNoLongerRegistered_KeepsTheTimeoutFailure()
    {
        var error = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}00:01:00.";
        var job = CreateTimedOutJob("job-timeout-no-backend") with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = error
        };
        var (store, getPersisted) = CreateJobStore(job);

        await new ExecutionJobReconciler(
                store, [], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance)
            .ReconcileExecutionJobAsync(job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
        getPersisted()!.ErrorMessage.Should().Be(error);
    }

    private static ExecutionJobRecord CreateTimedOutJob(string operationId)
    {
        var now = DateTimeOffset.UtcNow;
        return CreateJob(operationId, "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = $"remote-{operationId}",
            ClaimedBy = "worker-1",
            ClaimedAt = now.AddMinutes(-10),
            LastHeartbeatAt = now,
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromMinutes(1) }
        };
    }

    [UnitTest]
    public async Task SubmissionRollback_LicenseExpiredMeanwhile_KeepsTheLicenseFailure()
    {
        var job = CreateJob("job-license-rollback", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            Status = ExecutionJobStatus.Queued,
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = ExecutionJobCancellationHelper.LicenseExpiredError
        };
        var (store, getPersisted) = CreateJobStore(job);

        await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(store, job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
        getPersisted()!.ErrorMessage.Should().Be(ExecutionJobCancellationHelper.LicenseExpiredError);
        ExecutionJobSubmissionHelper.IsSubmissionRollback(getPersisted()!).Should().BeTrue();
    }
}
