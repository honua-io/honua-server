// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Buffers recent server errors and slow database queries in bounded queues and flushes them
// away from request paths to the shared database store.
internal sealed partial class SharedRecentServerEventWriter(
    IServiceScopeFactory scopeFactory,
    ILogger<SharedRecentServerEventWriter> logger) : BackgroundService, ISlowQueryRecorder
{
    internal const int MaxQueueSize = 1_024;
    internal const int MaxRowsPerTable = 50_000;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(7);

    private readonly BoundedEventQueue<RecentServerErrorRecord> _errors = new();
    private readonly BoundedEventQueue<SlowDatabaseQueryRecord> _slowQueries = new();
    private DateTimeOffset _lastPrunedAt = DateTimeOffset.MinValue;

    public void EnqueueError(RecentErrorEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _errors.TryEnqueue(ToErrorRecord(entry));
    }

    public void Record(SlowDatabaseQueryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _slowQueries.TryEnqueue(record);
    }

    internal async Task FlushOnceAsync(CancellationToken cancellationToken)
    {
        var errorBatch = _errors.Drain();
        var queryBatch = _slowQueries.Drain();
        var shouldPrune = DateTimeOffset.UtcNow - _lastPrunedAt >= PruneInterval;
        if (errorBatch.Length == 0 && queryBatch.Length == 0 && !shouldPrune)
        {
            return;
        }

        try
        {
            await PersistBatchAsync(new FlushBatch
            {
                Errors = errorBatch,
                SlowQueries = queryBatch,
                ShouldPrune = shouldPrune,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex);
        }
    }

    private async Task PersistBatchAsync(FlushBatch batch, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IRecentServerObservabilityStore>();
        if (store is null)
        {
            return;
        }

        if (batch.Errors.Length > 0)
        {
            await store.AppendErrorsAsync(batch.Errors, cancellationToken).ConfigureAwait(false);
        }

        if (batch.SlowQueries.Length > 0)
        {
            await store.AppendSlowQueriesAsync(batch.SlowQueries, cancellationToken).ConfigureAwait(false);
        }

        if (batch.ShouldPrune)
        {
            await store.PruneAsync(new RecentServerEventRetention
            {
                KeepSince = DateTimeOffset.UtcNow - RetentionWindow,
                MaxRowsPerTable = MaxRowsPerTable,
            }, cancellationToken).ConfigureAwait(false);
            _lastPrunedAt = DateTimeOffset.UtcNow;
        }
    }

    private sealed class FlushBatch
    {
        public required RecentServerErrorRecord[] Errors { get; init; }

        public required SlowDatabaseQueryRecord[] SlowQueries { get; init; }

        public required bool ShouldPrune { get; init; }
    }

    internal static async Task<IReadOnlyList<RecentErrorEntry>> ReadRecentErrorsAsync(
        RecentErrorBuffer buffer,
        IRecentServerObservabilityStore? store,
        CancellationToken cancellationToken)
    {
        var local = buffer.Snapshot();
        if (store is null || buffer.Capacity <= 0)
        {
            return local;
        }

        try
        {
            var persisted = await store.ListRecentErrorsAsync(buffer.Capacity, cancellationToken).ConfigureAwait(false);
            return MergeErrors(local, persisted, buffer.Capacity);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return local;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await FlushOnceAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    internal static List<RecentErrorEntry> MergeErrors(
        IReadOnlyList<RecentErrorEntry> local,
        IReadOnlyList<RecentServerErrorRecord> persisted,
        int capacity)
    {
        var merged = new List<RecentErrorEntry>(persisted.Count + local.Count);
        var seen = new HashSet<(string CorrelationId, string Path, int StatusCode, string Message)>();
        foreach (var item in persisted.Select(ToErrorEntry).Concat(local))
        {
            var key = (item.CorrelationId, item.Path, item.StatusCode, item.Message);
            if (seen.Add(key))
            {
                merged.Add(item);
            }
        }

        merged.Sort(static (left, right) => right.Timestamp.CompareTo(left.Timestamp));
        return merged.Count <= capacity ? merged : merged.GetRange(0, capacity);
    }

    private sealed class BoundedEventQueue<T>
    {
        private readonly ConcurrentQueue<T> _queue = new();
        private int _count;

        public void TryEnqueue(T item)
        {
            if (Interlocked.Increment(ref _count) > MaxQueueSize)
            {
                Interlocked.Decrement(ref _count);
                return;
            }

            _queue.Enqueue(item);
        }

        public T[] Drain()
        {
            var batch = new List<T>();
            while (_queue.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _count);
                batch.Add(item);
            }

            return batch.ToArray();
        }
    }

    private static RecentServerErrorRecord ToErrorRecord(RecentErrorEntry entry)
        => new()
        {
            RecordedAt = entry.Timestamp,
            EventId = Guid.NewGuid(),
            InstanceId = entry.InstanceId ?? string.Empty,
            CorrelationId = entry.CorrelationId,
            Path = entry.Path,
            StatusCode = entry.StatusCode,
            Message = entry.Message,
            ErrorType = entry.ErrorType,
            RouteTemplate = entry.RouteTemplate,
            Protocol = entry.Protocol,
            Operation = entry.Operation,
            Service = entry.Service,
            LayerIds = entry.LayerIds ?? [],
            ExceptionType = entry.ExceptionType,
        };

    private static RecentErrorEntry ToErrorEntry(RecentServerErrorRecord record)
        => new()
        {
            Timestamp = record.RecordedAt,
            InstanceId = record.InstanceId.Length == 0 ? null : record.InstanceId,
            CorrelationId = record.CorrelationId,
            Path = record.Path,
            StatusCode = record.StatusCode,
            Message = record.Message,
            ErrorType = record.ErrorType,
            RouteTemplate = record.RouteTemplate,
            Protocol = record.Protocol,
            Operation = record.Operation,
            Service = record.Service,
            LayerIds = record.LayerIds.Count == 0 ? null : record.LayerIds,
            ExceptionType = record.ExceptionType,
        };

    [LoggerMessage(EventId = 9477, Level = LogLevel.Debug, Message = "Failed to flush recent server observability events to the shared store.")]
    private static partial void LogFlushFailed(ILogger logger, Exception exception);
}
