// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Server.Features.Admin.LayerUsage;

// Requests hand their sample to a bounded buffer and never wait for storage. One loop writes the
// buffer in batches, on a timer and as soon as the buffer is half full, and a graceful stop writes
// what is left. A crash loses the samples taken since the last flush: at most one flush interval and
// one write while storage is healthy, and never more than the buffer plus one batch. A full buffer drops new samples
// and counts them.
internal sealed partial class LayerUsageRecorder : BackgroundService
{
    internal const int BufferCapacity = 10_000;
    internal const int EarlyFlushCount = BufferCapacity / 2;
    internal const int BatchSize = 500;
    internal static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);

    // Outlasts a database failover; after that the batch is given up so that rows the database will
    // never accept cannot block the ones behind them.
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(5);

    private readonly Channel<LayerUsageRecord> _buffer = Channel.CreateBounded<LayerUsageRecord>(
        new BoundedChannelOptions(BufferCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<bool> _flushRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly List<LayerUsageRecord> _batch = new(BatchSize);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LayerUsageAuditSinkExporter _exporter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LayerUsageRecorder> _logger;
    private readonly LayerUsageDropCounter _dropped = new();
    private long? _batchFirstFailedAt;
    private volatile bool _storeIsFailing;

    public LayerUsageRecorder(
        IServiceScopeFactory scopeFactory,
        LayerUsageAuditSinkExporter exporter,
        TimeProvider timeProvider,
        ILogger<LayerUsageRecorder> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal long DroppedCount => _dropped.Total;

    internal TimeSpan ShutdownWriteLimit { get; set; } = LayerUsageShutdown.Limit;

    public void Record(LayerUsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!_buffer.Writer.TryWrite(record))
        {
            CountDropped(1);
        }

        // While storage fails only the timer retries, or a full buffer would retry on every request.
        if (!_storeIsFailing && _buffer.Reader.Count >= EarlyFlushCount)
        {
            _flushRequests.Writer.TryWrite(true);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await LayerUsageShutdown
            .TryFinishAsync(() => StopLoopAndWriteWhatIsLeftAsync(cancellationToken), ShutdownWriteLimit, cancellationToken)
            .ConfigureAwait(false);

        // A write that outlived the limit may still succeed, so these samples are unconfirmed, not known lost.
        var unconfirmed = _batch.Count + _buffer.Reader.Count;
        if (unconfirmed > 0)
        {
            _dropped.Add(unconfirmed);
            LogUnconfirmedAtStop(_logger, unconfirmed);
        }
    }

    private async Task StopLoopAndWriteWhatIsLeftAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ShutdownWriteLimit);
        await base.StopAsync(limit.Token).ConfigureAwait(false);
        if (limit.IsCancellationRequested)
        {
            // The loop may still be using the batch.
            return;
        }

        try
        {
            await FlushAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            // StopAsync reports what this write left behind.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var timer = _timeProvider.CreateTimer(
            _ => _flushRequests.Writer.TryWrite(true), state: null, FlushInterval, FlushInterval);
        try
        {
            await foreach (var _ in _flushRequests.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // StopAsync writes the batch this flush left behind.
        }
    }

    // Stops after a batch that is not full: samples that arrive during a write wait for the next flush
    // rather than each becoming a small transaction.
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        bool mayHoldMore;
        do
        {
            if (!TryFillBatch() || !await TryStoreBatchAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            mayHoldMore = _batch.Count == BatchSize;
            _batch.Clear();
            _batchFirstFailedAt = null;
            _storeIsFailing = false;
        }
        while (mayHoldMore);
    }

    private bool TryFillBatch()
    {
        while (_batch.Count < BatchSize && _buffer.Reader.TryRead(out var record))
        {
            _batch.Add(record);
        }

        return _batch.Count > 0;
    }

    // True when the batch is finished with, stored or given up; false keeps it for the next flush.
    private async Task<bool> TryStoreBatchAsync(CancellationToken cancellationToken)
    {
        LayerUsageRecord[] batch = [.. _batch];
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ILayerUsageStore>();
            await store.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return GiveUpWhenFailingTooLong(batch.Length, ex);
        }

        _exporter.Enqueue(batch);
        return true;
    }

    private bool GiveUpWhenFailingTooLong(int batchLength, Exception exception)
    {
        var now = _timeProvider.GetTimestamp();
        if (_batchFirstFailedAt is not { } firstFailedAt)
        {
            _batchFirstFailedAt = now;
            _storeIsFailing = true;
            LogStoreFailed(_logger, batchLength, exception);
            return false;
        }

        if (_timeProvider.GetElapsedTime(firstFailedAt, now) < GiveUpAfter)
        {
            return false;
        }

        CountDropped(batchLength);
        return true;
    }

    private void CountDropped(int count)
    {
        if (_dropped.AddAndGetTotalToLog(count) is { } total)
        {
            LogDropped(_logger, total);
        }
    }

    [LoggerMessage(
        EventId = 7350,
        Level = LogLevel.Warning,
        Message = "Storing {SampleCount} layer usage sample(s) failed; the batch is kept and retried.")]
    private static partial void LogStoreFailed(ILogger logger, int sampleCount, Exception exception);

    [LoggerMessage(
        EventId = 7351,
        Level = LogLevel.Warning,
        Message = "{DroppedCount} layer usage sample(s) were dropped since this server started because the buffer was full or storage kept failing.")]
    private static partial void LogDropped(ILogger logger, long droppedCount);

    [LoggerMessage(
        EventId = 7356,
        Level = LogLevel.Warning,
        Message = "The server stopped before {SampleCount} layer usage sample(s) were confirmed as stored; they may be lost.")]
    private static partial void LogUnconfirmedAtStop(ILogger logger, int sampleCount);
}
