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
    public async Task StartAsync_DeferredResubmission_DiscardsThePreviousOutcome()
    {
        using var backend = CreateBackend(maxConcurrent: 1);
        var job = CreateJob("job-deferred-resubmission", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var first = await backend.StartAsync(job);
        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = first.ProviderOperationId };
        (await WaitForTerminalAsync(backend, running)).Status.Should().Be(ExecutionJobStatus.Succeeded);

        var blocker = CreateJob("job-occupying-slot", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
        });
        var blocking = await backend.StartAsync(blocker);
        var blockingJob = blocker with { Status = blocking.Status, ProviderOperationId = blocking.ProviderOperationId };
        var launched = await PollAsync(async () =>
        {
            var observation = await backend.ObserveAsync(blockingJob);
            return observation.Status == ExecutionJobStatus.Running ? observation : null;
        });

        var resubmitted = await backend.StartAsync(job);
        resubmitted.Status.Should().Be(ExecutionJobStatus.Provisioning);
        var pending = job with { Status = resubmitted.Status, ProviderOperationId = resubmitted.ProviderOperationId };
        (await backend.ObserveAsync(pending)).Status.Should().Be(ExecutionJobStatus.Provisioning);
        (await backend.CancelAsync(pending)).Status.Should().Be(ExecutionJobStatus.Cancelled);

        await backend.CancelAsync(blockingJob with { Status = launched.Status, ProviderOperationId = launched.ProviderOperationId });
    }

    [Fact]
    public async Task AcknowledgePersistedObservation_BeforeProcessReclamation_DoesNotRetainCancellation()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-acknowledged-cancellation", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
        });
        var start = await backend.StartAsync(job);
        var running = job with { Status = start.Status, ProviderOperationId = start.ProviderOperationId, AttemptCount = 1 };

        (await backend.CancelAsync(running)).Status.Should().Be(ExecutionJobStatus.Cancelled);
        backend.AcknowledgePersistedObservation(running with { Status = ExecutionJobStatus.Cancelled });

        (await WaitForTerminalAsync(backend, running)).Status.Should().Be(ExecutionJobStatus.Cancelled);
        (await backend.ObserveAsync(running)).Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [Fact]
    public async Task ReconcileAsync_OutcomeWriteLosesCas_LeavesSuccessForNextSweep()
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
            .Returns(false, true);
        var reconciler = new ExecutionJobReconciler(store, [backend], Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);
        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        await store.Received(2).TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Succeeded),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Failed),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        (await backend.ObserveAsync(running)).Status.Should().Be(ExecutionJobStatus.Failed);
    }
}
