// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Infrastructure;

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

    private readonly BufferedBatchWriter<LayerUsageRecord> _buffer;
    private readonly ILogger<LayerUsageRecorder> _logger;

    public LayerUsageRecorder(
        LayerUsageBatchWriter writer,
        TimeProvider timeProvider,
        ILogger<LayerUsageRecorder> logger)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _buffer = new BufferedBatchWriter<LayerUsageRecord>(
            writer.WriteAsync,
            new BufferedBatchWriterOptions
            {
                BufferCapacity = BufferCapacity,
                EarlyFlushCount = EarlyFlushCount,
                BatchSize = BatchSize,
                FlushInterval = FlushInterval,
                GiveUpAfter = GiveUpAfter,
                ShutdownWriteLimit = LayerUsageShutdown.Limit,
            },
            timeProvider)
        {
            Callbacks = new BufferedBatchWriterCallbacks
            {
                OnBatchFailed = (count, ex) => LogStoreFailed(_logger, count, ex),
                OnDroppedToLog = total => LogDropped(_logger, total),
                OnUnconfirmedAtStop = count => LogUnconfirmedAtStop(_logger, count),
            }
        };
    }

    internal long DroppedCount => _buffer.DroppedCount;

    internal TimeSpan ShutdownWriteLimit
    {
        get => _buffer.ShutdownWriteLimit;
        set => _buffer.ShutdownWriteLimit = value;
    }

    public void Record(LayerUsageRecord record) => _buffer.Enqueue(record);

    public override Task StopAsync(CancellationToken cancellationToken)
        => _buffer.StopAndFlushAsync(base.StopAsync, cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => _buffer.RunAsync(stoppingToken);

    internal Task FlushAsync(CancellationToken cancellationToken)
        => _buffer.FlushAsync(cancellationToken);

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
