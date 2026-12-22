// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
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

public sealed class JobReconciliationRecoveryTests
{
    // HttpRequestException, IOException, uncancelled inner TaskCanceledException, and AggregateException
    // with a transient error outside InnerExceptions[0] must be classified as transient.
    [UnitTheory]
    [MemberData(nameof(TransientFailureCases))]
    public void IsTransientInfrastructureFailure_RecognizesTransientNetworkAndAggregateErrors(Exception exception)
    {
        ExecutionJobReconciler.IsTransientInfrastructureFailure(exception).Should().BeTrue();
    }

    public static TheoryData<Exception> TransientFailureCases() => new()
    {
        new HttpRequestException("connection dropped"),
        new IOException("broken pipe"),
        new TaskCanceledException("http client timeout"),
        new AggregateException(new InvalidOperationException("non-transient first"), new TimeoutException("transient second"))
    };

    // A non-OCE error raised after lease loss must not stamp the job terminal Failed.
    [UnitTest]
    public async Task ReconcileExecutionJob_LeaseLostBeforeNonOceError_DoesNotFailJob()
    {
        var job = CreateJob("job-lease-lost-nonoce", "aws-batch", BatchComputeTargetKind.AwsBatch);
        var leaseLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (store, getPersisted) = CreateJobStore(job, () =>
        {
            leaseLost.TrySetResult();
            return false;
        });

        async Task<BatchComputeObservation> ObserveAfterLeaseLossAsync()
        {
            await leaseLost.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Task.Delay(50);
            throw new InvalidOperationException("wrapped cancellation after lease loss");
        }

        var backend = CreateBackend("aws-batch", BatchComputeTargetKind.AwsBatch);
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(_ => ObserveAfterLeaseLossAsync());

        var reconciler = new ExecutionJobReconciler(
            store, [backend], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance)
        {
            LeaseRenewInterval = TimeSpan.FromMilliseconds(20)
        };
        var act = () => reconciler.ReconcileExecutionJobAsync(job.OperationId);
        await act.Should().ThrowAsync<InvalidOperationException>();

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Running);
    }

    // If backend.CancelAsync throws transiently on license expiry, the job must stay non-terminal
    // with cancellation requested so the next sweep retries cancellation.
    [UnitTest]
    public async Task ReconcileExecutionJob_LicenseExpiredAndCancelThrows_KeepsJobNonTerminalForRetry()
    {
        using var expiry = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);

        var job = CreateJob("job-lic-cancel-fail", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "remote-job-1"
        };
        var (store, getPersisted) = CreateJobStore(job);
        var backend = CreateBackend("aws-batch", BatchComputeTargetKind.AwsBatch);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeObservation>>(_ => throw new HttpRequestException("transient provider error during cancel"));

        var reconciler = new ExecutionJobReconciler(
            store, [backend], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance, policy);

        expiry.Cancel();
        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var persisted = getPersisted()!;
        persisted.Status.IsTerminal().Should().BeFalse();
        persisted.CancellationRequestedAt.Should().NotBeNull();
        persisted.ErrorMessage.Should().Be("license expired");
        await backend.Received(1).CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
    }

    // If remote provider CancelAsync fails on timeout expiry, the job must not become terminal Failed.
    [UnitTest]
    public async Task JobReconciliationService_TimeoutExpiryAndRemoteCancelFails_KeepsJobNonTerminalWithCancelRequested()
    {
        var now = DateTimeOffset.UtcNow;
        var job = CreateJob("job-timeout-cancel-fail", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "remote-job-timeout-1",
            ClaimedBy = "worker-1",
            ClaimedAt = now.AddMinutes(-10),
            LastHeartbeatAt = now.AddSeconds(-5),
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromMinutes(1) }
        };
        var (store, getPersisted) = CreateJobStore(job);
        var backend = CreateBackend("aws-batch", BatchComputeTargetKind.AwsBatch);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeObservation>>(_ => throw new HttpRequestException("transient remote cancel failure"));

        using var service = new JobReconciliationService(
            store,
            Substitute.For<IJobQueue>(),
            Substitute.For<IQueueClaimReconciler>(),
            new ExecutionJobCancellationTokens(),
            [],
            null,
            NullLogger<JobReconciliationService>.Instance,
            new JobReconciliationContext { Backends = [backend] });

        await service.SweepActiveJobsAsync(CancellationToken.None);

        var persisted = getPersisted()!;
        persisted.Status.IsTerminal().Should().BeFalse();
        persisted.CancellationRequestedAt.Should().NotBeNull();
        await backend.Received(1).CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReconcileExecutionJob_LicenseExpiredAndCancelKeepsFailingPastTheLimit_FailsTheJob()
    {
        using var expiry = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);
        var job = CreateJob("job-lic-cancel-limit", "aws-batch", BatchComputeTargetKind.AwsBatch) with
        {
            ProviderOperationId = "remote-job-2",
            CancellationRequestedAt = DateTimeOffset.UtcNow - ExecutionJobCancellationHelper.ProviderCancelRetryLimit - TimeSpan.FromMinutes(1)
        };
        var (store, getPersisted) = CreateJobStore(job);
        var backend = CreateBackend("aws-batch", BatchComputeTargetKind.AwsBatch);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeObservation>>(_ => throw new InvalidOperationException("the provider refuses the cancel"));
        expiry.Cancel();

        await new ExecutionJobReconciler(
                store, [backend], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance, policy)
            .ReconcileExecutionJobAsync(job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task ReconcileExecutionJob_LicenseExpiredAndProviderStillRunning_KeepsJobNonTerminal()
    {
        using var expiry = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);
        var job = CreateJob("job-lic-propagating", "aws-batch", BatchComputeTargetKind.AwsBatch) with { ProviderOperationId = "remote-job-3" };
        var (store, getPersisted) = CreateJobStore(job);
        expiry.Cancel();

        await new ExecutionJobReconciler(
                store, [CreateCancellingBackend(ExecutionJobStatus.Running)], Substitute.For<IUniversalProgressStore>(),
                NullLogger<ExecutionJobReconciler>.Instance, policy)
            .ReconcileExecutionJobAsync(job.OperationId);

        getPersisted()!.Status.Should().Be(ExecutionJobStatus.Running);
        getPersisted()!.CancellationRequestedAt.Should().NotBeNull();
    }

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

    private static JobReconciliationService CreateSweep(IExecutionJobStore store, IBatchComputeBackend backend)
        => new(
            store,
            Substitute.For<IJobQueue>(),
            Substitute.For<IQueueClaimReconciler>(),
            new ExecutionJobCancellationTokens(),
            [],
            null,
            NullLogger<JobReconciliationService>.Instance,
            new JobReconciliationContext { Backends = [backend] });

    private static IBatchComputeBackend CreateCancellingBackend(ExecutionJobStatus observedAfterCancel)
    {
        var backend = CreateBackend("aws-batch", BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = observedAfterCancel });
        return backend;
    }

    private static IBatchComputeBackend CreateBackend(string name, BatchComputeTargetKind targetKind)
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(name);
        backend.TargetKind.Returns(targetKind);
        return backend;
    }

    private static ExecutionJobRecord CreateJob(string operationId, string backend, BatchComputeTargetKind targetKind)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-1),
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = targetKind,
                Backend = backend,
                WorkloadName = "test"
            }
        };
    }

    private static (IExecutionJobStore Store, Func<ExecutionJobRecord?> GetPersisted) CreateJobStore(
        ExecutionJobRecord initial,
        Func<bool>? onRenewLease = null)
    {
        var jobs = new ConcurrentDictionary<string, ExecutionJobRecord>(StringComparer.Ordinal)
        {
            [initial.OperationId] = initial with { Version = 1 }
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => jobs.TryGetValue(call.Arg<string>(), out var job) ? job : null);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var job = call.Arg<ExecutionJobRecord>();
                while (true)
                {
                    if (!jobs.TryGetValue(job.OperationId, out var current) || current.Version != job.Version) return false;
                    if (jobs.TryUpdate(job.OperationId, job with { Version = current.Version + 1 }, current)) return true;
                }
            });
        store.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(_ => jobs.Values.ToList());
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => onRenewLease?.Invoke() ?? true);
        return (store, () => jobs.TryGetValue(initial.OperationId, out var current) ? current : null);
    }
}
