// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;

namespace Honua.Server.Features.Infrastructure;

internal sealed record BufferedBatchWriterOptions
{
    public required int BufferCapacity { get; init; }

    public required int EarlyFlushCount { get; init; }

    public required int BatchSize { get; init; }

    public required TimeSpan FlushInterval { get; init; }

    public required TimeSpan GiveUpAfter { get; init; }

    public TimeSpan ShutdownWriteLimit { get; init; } = TimeSpan.FromSeconds(5);
}

internal sealed record BufferedBatchWriterCallbacks
{
    public Action<int, Exception>? OnBatchFailed { get; init; }

    public Action<long>? OnDroppedToLog { get; init; }

    public Action<int>? OnUnconfirmedAtStop { get; init; }
}

// Buffers records in memory without blocking callers, writes them in batches on a timer or
// when the buffer crosses its early-flush threshold, retries while storage is unavailable,
// gives up on a batch after GiveUpAfter so later records are not blocked, and counts drops.
internal sealed class BufferedBatchWriter<T>
{
    private readonly Channel<T> _buffer;
    private readonly Channel<bool> _flushRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly List<T> _batch;
    private readonly Func<T[], CancellationToken, Task> _writeBatch;
    private readonly BufferedBatchWriterOptions _options;
    private readonly TimeProvider _timeProvider;
    private long _dropped;
    private long? _batchFirstFailedAt;
    private volatile bool _storeIsFailing;

    public BufferedBatchWriter(
        Func<T[], CancellationToken, Task> writeBatch,
        BufferedBatchWriterOptions options,
        TimeProvider timeProvider)
    {
        _writeBatch = writeBatch ?? throw new ArgumentNullException(nameof(writeBatch));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _buffer = Channel.CreateBounded<T>(
            new BoundedChannelOptions(options.BufferCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        _batch = new List<T>(options.BatchSize);
        ShutdownWriteLimit = options.ShutdownWriteLimit;
    }

    public BufferedBatchWriterCallbacks Callbacks { get; init; } = new();

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public TimeSpan ShutdownWriteLimit { get; set; }

    public void Enqueue(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_buffer.Writer.TryWrite(item))
        {
            CountDropped(1);
        }

        // While storage fails only the timer retries, or a full buffer would retry on every caller.
        if (!_storeIsFailing && _buffer.Reader.Count >= _options.EarlyFlushCount)
        {
            _flushRequests.Writer.TryWrite(true);
        }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        await using var timer = _timeProvider.CreateTimer(
            _ => _flushRequests.Writer.TryWrite(true), state: null, _options.FlushInterval, _options.FlushInterval);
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

    public async Task StopAndFlushAsync(Func<CancellationToken, Task> stopLoop, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stopLoop);
        await TryFinishAsync(
            () => StopLoopAndFlushRemainingAsync(stopLoop, cancellationToken),
            ShutdownWriteLimit,
            cancellationToken).ConfigureAwait(false);

        // A write that outlived the limit may still succeed, so these items are unconfirmed, not known lost.
        var unconfirmed = _batch.Count + _buffer.Reader.Count;
        if (unconfirmed > 0)
        {
            Interlocked.Add(ref _dropped, unconfirmed);
            Callbacks.OnUnconfirmedAtStop?.Invoke(unconfirmed);
        }
    }

    // Stops after a batch that is not full: items arriving during a write wait for the next flush
    // rather than each becoming a small transaction.
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        bool mayHoldMore;
        do
        {
            if (!TryFillBatch() || !await TryStoreBatchAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            mayHoldMore = _batch.Count == _options.BatchSize;
            _batch.Clear();
            _batchFirstFailedAt = null;
            _storeIsFailing = false;
        }
        while (mayHoldMore);
    }

    internal async Task StopLoopAndFlushRemainingAsync(Func<CancellationToken, Task> stopLoop, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ShutdownWriteLimit);
        try
        {
            await stopLoop(limit.Token).ConfigureAwait(false);
            if (limit.IsCancellationRequested)
            {
                // The loop may still be using the batch.
                return;
            }

            await FlushAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            // StopAndFlushAsync reports what was left behind.
        }
    }

    private static async Task TryFinishAsync(Func<Task> work, TimeSpan limit, CancellationToken cancellationToken)
    {
        var running = Task.Run(work, CancellationToken.None);
        if (await Task.WhenAny(running, Task.Delay(limit, cancellationToken)).ConfigureAwait(false) != running)
        {
            return;
        }

        await running.ConfigureAwait(false);
    }

    private bool TryFillBatch()
    {
        while (_batch.Count < _options.BatchSize && _buffer.Reader.TryRead(out var item))
        {
            _batch.Add(item);
        }

        return _batch.Count > 0;
    }

    // True when the batch is finished with, stored or given up; false keeps it for the next flush.
    private async Task<bool> TryStoreBatchAsync(CancellationToken cancellationToken)
    {
        T[] batch = [.. _batch];
        try
        {
            await _writeBatch(batch, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return GiveUpWhenFailingTooLong(batch.Length, ex);
        }
    }

    private bool GiveUpWhenFailingTooLong(int batchLength, Exception exception)
    {
        var now = _timeProvider.GetTimestamp();
        if (_batchFirstFailedAt is not { } firstFailedAt)
        {
            _batchFirstFailedAt = now;
            _storeIsFailing = true;
            Callbacks.OnBatchFailed?.Invoke(batchLength, exception);
            return false;
        }

        if (_timeProvider.GetElapsedTime(firstFailedAt, now) < _options.GiveUpAfter)
        {
            return false;
        }

        CountDropped(batchLength);
        return true;
    }

    private void CountDropped(int count)
    {
        var total = Interlocked.Add(ref _dropped, count);
        var before = total - count;
        if (before == 0 || long.Log2(total) != long.Log2(before))
        {
            Callbacks.OnDroppedToLog?.Invoke(total);
        }
    }
}
