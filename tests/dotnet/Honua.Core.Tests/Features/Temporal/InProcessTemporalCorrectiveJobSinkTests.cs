// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Temporal;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features.Temporal;

public sealed class InProcessTemporalCorrectiveJobSinkTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_PersistsQueuedProgress_AndRunsToCompleted()
    {
        var store = new RecordingProgressStore();
        var sink = CreateSink(store);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (jobId, status) = await sink.SubmitAsync(Job(0, async _ => await gate.Task));

        status.Should().Be("Queued");
        jobId.Should().StartWith("temporal-");

        var processing = await WaitForStatusAsync(store, jobId, OperationStatus.Processing);
        processing.ServiceId.Should().Be("svc");
        processing.OperationName.Should().Be("temporal.rollback");

        gate.SetResult();

        var completed = await WaitForStatusAsync(store, jobId, OperationStatus.Completed);
        completed.CompletedAt.Should().NotBeNull();
        completed.ErrorMessage.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_WhenWorkFails_RecordsFailedStatusWithoutLeakingExceptionMessage()
    {
        var store = new RecordingProgressStore();
        var sink = CreateSink(store);

        var (jobId, _) = await sink.SubmitAsync(
            Job(3, _ => throw new InvalidOperationException("relation \"secret_table\" violated constraint")));

        var failed = await WaitForStatusAsync(store, jobId, OperationStatus.Failed);
        failed.ErrorMessage.Should().Be("The corrective run failed.");
        failed.ErrorMessage.Should().NotContain("secret_table");
        failed.CompletedAt.Should().NotBeNull();
        failed.LayerId.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_WhenRollbackIsIncomplete_RecordsFailedStatusWithTheReason()
    {
        var store = new RecordingProgressStore();
        var sink = CreateSink(store);

        var (jobId, _) = await sink.SubmitAsync(
            Job(3, _ => throw new TemporalRollbackIncompleteException("No feature was changed.")));

        var failed = await WaitForStatusAsync(store, jobId, OperationStatus.Failed);
        failed.ErrorMessage.Should().Be("No feature was changed.");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_WhenTerminalStateRecordedExternally_DoesNotOverwriteIt()
    {
        var store = new RecordingProgressStore();
        var sink = CreateSink(store);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (jobId, _) = await sink.SubmitAsync(Job(0, async _ => await gate.Task));
        await WaitForStatusAsync(store, jobId, OperationStatus.Processing);

        // Simulate another writer recording a terminal state before the sink's own terminal write.
        var current = (await store.GetProgressAsync<TemporalCorrectiveJobProgress>(jobId))!;
        await store.SetProgressAsync(
            jobId, current with { Status = OperationStatus.Cancelled, CompletedAt = DateTimeOffset.UtcNow });

        gate.SetResult();

        var rejected = await store.FirstRejectedConditionalWrite.WaitAsync(WaitTimeout);
        rejected.Outcome.Should().Be(ProgressCompareAndSetOutcome.StatusMismatch);

        var final = await store.GetProgressAsync<TemporalCorrectiveJobProgress>(jobId);
        final!.Status.Should().Be(
            OperationStatus.Cancelled,
            "the sink's terminal compare-and-set must not clobber a terminal state another writer recorded");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_WithoutProgressStore_StillRunsWork()
    {
        var sink = CreateSink(progressStore: null);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (jobId, status) = await sink.SubmitAsync(Job(0, _ =>
        {
            ran.SetResult();
            return Task.CompletedTask;
        }));

        status.Should().Be("Queued");
        jobId.Should().NotBeNullOrWhiteSpace();
        await ran.Task.WaitAsync(WaitTimeout);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_RecordsTheSubmittingTenantAsProgressOwner()
    {
        var store = new RecordingProgressStore();
        var sink = CreateSink(store);

        var (jobId, _) = await sink.SubmitAsync(
            Job(0, _ => Task.CompletedTask) with { TenantId = "tenant-a" });

        var completed = await WaitForStatusAsync(store, jobId, OperationStatus.Completed);
        completed.TenantId.Should().Be("tenant-a");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TenantOwnedSink_StampsTheRequestTenantOnTheJob()
    {
        var store = new RecordingProgressStore();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-b");
        var sink = new TenantOwnedTemporalCorrectiveJobSink(CreateSink(store), tenant);

        var (jobId, _) = await sink.SubmitAsync(Job(0, _ => Task.CompletedTask));

        var completed = await WaitForStatusAsync(store, jobId, OperationStatus.Completed);
        completed.TenantId.Should().Be("tenant-b");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_RunsTheWorkAsTheTenantThatSubmittedIt()
    {
        var store = new RecordingProgressStore();
        string? tenantDuringWork = null;
        var job = Job(3, _ =>
        {
            tenantDuringWork = BackgroundJobTenant.Current;
            return Task.CompletedTask;
        });

        var (jobId, _) = await CreateSink(store).SubmitAsync(job with { TenantId = "owner" });

        await WaitForStatusAsync(store, jobId, OperationStatus.Completed);
        tenantDuringWork.Should().Be("owner");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_WhenInitialProgressWriteFails_LaterTransitionsPersistCompletedRecord()
    {
        var store = new RecordingProgressStore();
        store.FailNextSetProgressOnce();
        var sink = CreateSink(store);

        var (jobId, status) = await sink.SubmitAsync(Job(2, _ => Task.CompletedTask));

        status.Should().Be("Queued");
        var completed = await WaitForStatusAsync(store, jobId, OperationStatus.Completed);
        completed.LayerId.Should().Be(2);
        completed.CompletedAt.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StopAsync_WaitsForInFlightCorrectiveJobToPersistCancelledStatus()
    {
        var store = new RecordingProgressStore();
        using var stoppingCts = new CancellationTokenSource();
        await using var provider = BuildHostedServiceProvider(store, stoppingCts.Token);
        var hostedServices = provider.GetServices<IHostedService>().ToArray();
        var sink = provider.GetRequiredService<InProcessTemporalCorrectiveJobSink>();

        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCancelCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (jobId, _) = await sink.SubmitAsync(Job(4, async token =>
        {
            workStarted.SetResult();
            using var registration = token.Register(() => cancellationObserved.TrySetResult());
            await cancellationObserved.Task;
            await allowCancelCompletion.Task;
            token.ThrowIfCancellationRequested();
        }));

        await workStarted.Task.WaitAsync(WaitTimeout);
        await WaitForStatusAsync(store, jobId, OperationStatus.Processing);
        await stoppingCts.CancelAsync();
        await cancellationObserved.Task.WaitAsync(WaitTimeout);

        hostedServices.Should().NotBeEmpty();
        var stopTask = Task.WhenAll(hostedServices.Select(service => service.StopAsync(CancellationToken.None)));
        stopTask.IsCompleted.Should().BeFalse();

        allowCancelCompletion.SetResult();
        await stopTask.WaitAsync(WaitTimeout);

        var final = await store.GetProgressAsync<TemporalCorrectiveJobProgress>(jobId);
        final.Should().NotBeNull();
        final!.Status.Should().Be(OperationStatus.Cancelled);
        final.CompletedAt.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StopAsync_WhenShutdownDeadlinePasses_WarnsHowManyJobsAreStillRunning()
    {
        var logger = new CapturingLogger();
        var sink = new InProcessTemporalCorrectiveJobSink(logger, new RecordingProgressStore());
        var finishWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await sink.SubmitAsync(Job(5, _ => finishWork.Task));
        await sink.SubmitAsync(Job(6, _ => finishWork.Task));

        await sink.StopAsync(new CancellationToken(canceled: true));
        finishWork.SetResult();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("2 temporal corrective job(s) still running");
    }

    private static ServiceProvider BuildHostedServiceProvider(
        RecordingProgressStore store,
        CancellationToken stoppingToken)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stoppingToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUniversalProgressStore>(store);
        services.AddSingleton(lifetime);
        services.AddTemporalHistory();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static TemporalCorrectiveJob Job(int layerId, Func<CancellationToken, Task> work)
        => new() { OperationName = "temporal.rollback", ServiceId = "svc", LayerId = layerId, Work = work };

    private static InProcessTemporalCorrectiveJobSink CreateSink(IUniversalProgressStore? progressStore)
        => new(NullLogger<InProcessTemporalCorrectiveJobSink>.Instance, progressStore);

    private static async Task<TemporalCorrectiveJobProgress> WaitForStatusAsync(
        RecordingProgressStore store,
        string jobId,
        OperationStatus status)
    {
        var deadline = DateTime.UtcNow.Add(WaitTimeout);
        while (DateTime.UtcNow < deadline)
        {
            var progress = await store.GetProgressAsync<TemporalCorrectiveJobProgress>(jobId);
            if (progress?.Status == status)
            {
                return progress;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"Job '{jobId}' did not reach status '{status}' within {WaitTimeout}.");
    }

    private sealed class CapturingLogger : ILogger<InProcessTemporalCorrectiveJobSink>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class RecordingProgressStore : IUniversalProgressStore
    {
        private readonly ConcurrentDictionary<string, IOperationProgress> _entries = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<ProgressCompareAndSetResult> _firstRejectedConditionalWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remainingSetFailures;

        public Task<ProgressCompareAndSetResult> FirstRejectedConditionalWrite => _firstRejectedConditionalWrite.Task;

        public void FailNextSetProgressOnce() => Interlocked.Exchange(ref _remainingSetFailures, 1);

        public Task SetProgressAsync(string operationId, IOperationProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (_remainingSetFailures > 0 && Interlocked.Decrement(ref _remainingSetFailures) >= 0)
            {
                return Task.FromException(new InvalidOperationException("transient progress store outage"));
            }

            _entries[operationId] = progress;
            return Task.CompletedTask;
        }

        public Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                ProgressCompareAndSetResult result;
                if (!_entries.TryGetValue(write.OperationId, out var current))
                {
                    result = ProgressCompareAndSetResult.NotFound;
                }
                else if (current.Status != expectedStatus)
                {
                    result = ProgressCompareAndSetResult.StatusMismatch(current);
                }
                else if (_entries.TryUpdate(write.OperationId, write.Progress, current))
                {
                    result = ProgressCompareAndSetResult.Updated;
                }
                else
                {
                    continue;
                }

                if (result.Outcome != ProgressCompareAndSetOutcome.Updated)
                {
                    _firstRejectedConditionalWrite.TrySetResult(result);
                }

                return Task.FromResult(result);
            }
        }

        public Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult(_entries.TryGetValue(operationId, out var progress) ? progress as TProgress : null);

        public Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _entries.TryGetValue(operationId, out var progress);
            return Task.FromResult(progress);
        }

        public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _entries.TryRemove(operationId, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(OperationType? operationType = null, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> ids = _entries
                .Where(kvp => operationType == null || kvp.Value.Type == operationType.Value)
                .Select(kvp => kvp.Key)
                .ToArray();
            return Task.FromResult(ids);
        }

        public Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(OperationType operationType, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
        {
            IReadOnlyList<TProgress> operations = _entries.Values
                .Where(progress => progress.Type == operationType)
                .OfType<TProgress>()
                .ToArray();
            return Task.FromResult(operations);
        }
    }
}
