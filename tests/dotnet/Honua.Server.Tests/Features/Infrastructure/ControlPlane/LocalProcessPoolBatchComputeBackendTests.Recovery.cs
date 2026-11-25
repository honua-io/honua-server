// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class LocalProcessPoolBatchComputeBackendTests
{
    [Fact]
    public async Task ObserveAsync_TerminalOutcomeCanBeReadAgainWhileStoreRecordIsRunning()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-repeated-observation", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var start = await backend.StartAsync(job);
        var running = job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = start.ProviderOperationId,
            AttemptCount = 1
        };

        var terminal = await WaitForTerminalAsync(backend, running);

        terminal.Status.Should().Be(ExecutionJobStatus.Succeeded);
        (await backend.ObserveAsync(running)).Should().BeEquivalentTo(terminal);

        var retry = running with { ManualRetryGeneration = running.ManualRetryGeneration + 1 };
        (await backend.ObserveAsync(retry)).Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [Fact]
    public async Task CancelAsync_AfterTerminalObservation_ReturnsCompletedOutcome()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-cancel-after-completion", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var start = await backend.StartAsync(job);
        var running = job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = start.ProviderOperationId,
            AttemptCount = 1
        };
        var completed = await WaitForTerminalAsync(backend, running);

        var cancelled = await backend.CancelAsync(running);

        completed.Status.Should().Be(ExecutionJobStatus.Succeeded);
        cancelled.Should().BeEquivalentTo(completed);
    }

    [Fact]
    public async Task ReconcileAsync_OutcomeWriteFails_LeavesSuccessForNextSweep()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-outcome-write-failed", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var start = await backend.StartAsync(job);
        var running = job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = start.ProviderOperationId,
            AttemptCount = 1
        };
        (await WaitForTerminalAsync(backend, running)).Status.Should().Be(ExecutionJobStatus.Succeeded);

        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(running);
        store.TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Succeeded),
                Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("Write failed")), Task.FromResult(true));
        var reconciler = new ExecutionJobReconciler(store, [backend], Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await FluentActions.Awaiting(() => reconciler.ReconcileExecutionJobAsync(job.OperationId))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Write failed");
        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        await store.Received(2).TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Succeeded),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Failed),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_RetrySubmissionWriteFails_RecoversLaunchedAttempt()
    {
        using var backend = CreateBackend();
        var queued = CreateDueProcessRetry();

        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var durable = queued;
        store.GetAsync(queued.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var update = call.Arg<ExecutionJobRecord>();
                if (update.Status == ExecutionJobStatus.Running)
                {
                    return Task.FromException<bool>(new InvalidOperationException("Submission write failed"));
                }

                durable = update with { Version = update.Version + 1 };
                return Task.FromResult(true);
            });
        var reconciler = new ExecutionJobReconciler(store, [backend], Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(queued.OperationId);
        durable.Should().Match<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Provisioning && row.AttemptCount == 1);

        (await WaitForTerminalAsync(backend, durable)).Status.Should().Be(ExecutionJobStatus.Succeeded);
        await reconciler.ReconcileExecutionJobAsync(queued.OperationId);

        durable.Status.Should().Be(ExecutionJobStatus.Succeeded);
        durable.AttemptCount.Should().Be(2);
        durable.ProviderOperationId.Should().Be(LocalProcessPoolBatchComputeBackend.LaunchedMarkerPrefix + queued.OperationId);
    }

    [Theory]
    [InlineData(ExecutionJobStatus.Running)]
    [InlineData(ExecutionJobStatus.Provisioning)]
    public async Task StartOnRemoteBackendAsync_LocalLaunchWriteFails_LeavesProvisioningForReconciliation(ExecutionJobStatus failingWrite)
    {
        using var backend = CreateBackend();
        var queued = CreateJob("job-direct-submission-write-failed", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var store = CreateSubmissionFailureStore(queued, failingWrite);
        var progress = Substitute.For<IUniversalProgressStore>();

        var accepted = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
            queued, backend, store, progress, TimeSpan.FromDays(1), NullLogger.Instance, CancellationToken.None);

        await store.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(row => row.Status == failingWrite && row.AttemptCount == 1),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        var durable = await store.GetAsync(queued.OperationId);
        accepted.Should().BeEquivalentTo(durable);
        accepted.Status.Should().Be(ExecutionJobStatus.Provisioning);
        (await WaitForTerminalAsync(backend, accepted)).Status.Should().Be(ExecutionJobStatus.Succeeded);

        var reconciler = new ExecutionJobReconciler(store, [backend], progress, NullLogger<ExecutionJobReconciler>.Instance);
        await reconciler.ReconcileExecutionJobAsync(queued.OperationId);

        (await store.GetAsync(queued.OperationId)).Should().Match<ExecutionJobRecord>(
            row => row.Status == ExecutionJobStatus.Succeeded && row.AttemptCount == 1);
    }

    private static IExecutionJobStore CreateSubmissionFailureStore(ExecutionJobRecord queued, ExecutionJobStatus failingWrite)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var durable = queued;
        store.GetAsync(queued.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var update = call.Arg<ExecutionJobRecord>();
                if (update.Status == failingWrite && update.AttemptCount == 1)
                {
                    return Task.FromException<bool>(new InvalidOperationException("Direct submission write failed"));
                }

                if (update.Status == ExecutionJobStatus.Running)
                {
                    return Task.FromResult(false);
                }

                durable = update with { Version = update.Version + 1 };
                return Task.FromResult(true);
            });
        return store;
    }

    private static ExecutionJobRecord CreateDueProcessRetry()
        => CreateJob("job-retry-submission-write-failed", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        }) with
        {
            AttemptCount = 1,
            NextRetryAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Status = ExecutionJobStatus.Queued
        };
}
