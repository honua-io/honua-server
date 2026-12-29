// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Collection("Unit")]
public sealed class JobReconcilerHardeningTests
{
    [UnitTest]
    public async Task ReconcileExecutionJobAsync_NonTransientErrorWithLiveRemoteJob_CancelsProviderBeforeFailing()
    {
        var job = CreateRemoteRunningJob("op-reconcile-err", "provider-123");
        var store = CreateLeaseAndCasStore(() => job, updated => job = updated);
        var backend = CreateFailingObserveBackend("test-remote", "provider-123");
        var reconciler = new ExecutionJobReconciler(
            store, [backend], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance);

        var act = () => reconciler.ReconcileExecutionJobAsync(job.OperationId, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await backend.Received(1).CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
        job.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    private static ExecutionJobRecord CreateRemoteRunningJob(string operationId, string providerId) => new()
    {
        OperationId = operationId,
        Status = ExecutionJobStatus.Running,
        ProviderOperationId = providerId,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            Backend = "test-remote",
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            WorkloadName = "wl"
        }
    };

    private static IExecutionJobStore CreateLeaseAndCasStore(Func<ExecutionJobRecord> read, Action<ExecutionJobRecord> write)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => read());
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { write(call.Arg<ExecutionJobRecord>()); return true; });
        return store;
    }

    private static IBatchComputeBackend CreateFailingObserveBackend(string name, string providerId)
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(name);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true });
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<BatchComputeObservation>(_ => throw new InvalidOperationException("boom"));
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled, ProviderOperationId = providerId });
        return backend;
    }

    [UnitTest]
    public async Task JobReconciliationService_MissingBackend_DoesNotReportCancellationSucceeded()
    {
        using var service = new JobReconciliationService(
            Substitute.For<IExecutionJobStore>(),
            Substitute.For<IJobQueue>(),
            Substitute.For<IQueueClaimReconciler>(),
            new ExecutionJobCancellationTokens(),
            [],
            null,
            NullLogger<JobReconciliationService>.Instance,
            new JobReconciliationContext { Backends = [] });
        var method = typeof(JobReconciliationService).GetMethod(
            "TryCancelRemoteProviderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var job = new ExecutionJobRecord
        {
            OperationId = "op-missing-backend",
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "provider-999",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                Backend = "missing-backend",
                TargetKind = BatchComputeTargetKind.AwsBatch,
                WorkloadName = "wl"
            }
        };

        var task = (Task<bool>)method.Invoke(service, [job, CancellationToken.None])!;
        var cancelled = await task;

        cancelled.Should().BeFalse();
    }

    [UnitTest]
    public void JobReconciliationService_ProviderOwnedJobWithoutClaimedAt_ExpiresUsingCreatedAt()
    {
        var method = typeof(JobReconciliationService).GetMethod(
            "ShouldExpireTimeout", BindingFlags.Static | BindingFlags.NonPublic)!;
        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = "op-remote-timeout",
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "provider-456",
            ClaimedAt = null,
            CreatedAt = now.AddHours(-3),
            UpdatedAt = now.AddHours(-3),
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromHours(1) },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                Backend = "honua-aws-batch",
                TargetKind = BatchComputeTargetKind.AwsBatch,
                WorkloadName = "wl"
            }
        };

        var expired = (bool)method.Invoke(null, [job, now])!;

        expired.Should().BeTrue();
    }

    [UnitTest]
    public async Task JobExecutionService_OutcomeRecoveryAtCap_TerminatesInsteadOfRequeueing()
    {
        var durable = new ExecutionJobRecord
        {
            OperationId = "op-recovery-cap",
            Status = ExecutionJobStatus.Provisioning,
            AttemptCount = 6,
            ClaimedBy = "worker-1",
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            CurrentPhase = $"{JobExecutionService.OutcomeRecoveryPhase} (attempt {JobExecutionService.MaxOutcomeRecoveryRetries + 1}/{JobExecutionService.MaxOutcomeRecoveryRetries})",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow,
            RetryPolicy = new JobRetryPolicy { MaxAttempts = 6 },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                Backend = LocalBatchComputeBackend.BackendId,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                WorkloadName = "wl"
            }
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { durable = call.Arg<ExecutionJobRecord>(); return true; });
        var queue = Substitute.For<IJobQueue>();
        var executor = Substitute.For<IJobExecutor, IJobOutcomeRecoveryExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(
            queue, store, [executor], new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);

        var processJob = typeof(JobExecutionService).GetMethod(
            "ProcessJobAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)processJob.Invoke(service, [durable.OperationId, durable.ClaimedBy!, CancellationToken.None])!;

        durable.Status.Should().Be(ExecutionJobStatus.Failed);
        await queue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
        await ((IJobOutcomeRecoveryExecutor)executor).DidNotReceiveWithAnyArgs()
            .RecoverOutcomeAsync(default!, default!, default);
    }
}
