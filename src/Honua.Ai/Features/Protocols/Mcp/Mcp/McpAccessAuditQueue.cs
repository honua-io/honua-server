// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;
using Honua.Core.Features.AuditLog.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp;

internal sealed record McpAccessAuditQueueOptions(int Capacity, TimeSpan BackpressureTimeout);

// MCP reads are frequent and the audit sink serializes every insert on one chain lock, so a
// request hands its access record to this bounded queue. One background writer drains the queue
// in batches (one chain lock per batch) and writes what is still queued when the host stops.
// Under transient spikes, EnqueueAsync applies bounded backpressure so bursts absorb cleanly;
// sustained overload beyond the backpressure timeout drops, counts, and logs a warning.
internal sealed class McpAccessAuditQueue : BackgroundService
{
    internal const int DefaultCapacity = 4096;
    internal const int MaxBatchSize = 256;
    internal static readonly TimeSpan DefaultBackpressureTimeout = TimeSpan.FromMilliseconds(100);

    private readonly Channel<AuditEvent> _channel;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<McpAccessAuditQueue> _logger;
    private readonly int _capacity;
    private readonly TimeSpan _backpressureTimeout;
    private long _dropped;
    private volatile bool _stopping;

    public McpAccessAuditQueue(IServiceScopeFactory scopeFactory, ILogger<McpAccessAuditQueue> logger)
        : this(scopeFactory, logger, new McpAccessAuditQueueOptions(DefaultCapacity, DefaultBackpressureTimeout))
    {
    }

    internal McpAccessAuditQueue(IServiceScopeFactory scopeFactory, ILogger<McpAccessAuditQueue> logger, int capacity)
        : this(scopeFactory, logger, new McpAccessAuditQueueOptions(capacity, DefaultBackpressureTimeout))
    {
    }

    internal McpAccessAuditQueue(
        IServiceScopeFactory scopeFactory,
        ILogger<McpAccessAuditQueue> logger,
        McpAccessAuditQueueOptions options)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BackpressureTimeout, TimeSpan.Zero);

        _scopeFactory = scopeFactory;
        _logger = logger;
        _capacity = options.Capacity;
        _backpressureTimeout = options.BackpressureTimeout;
        _channel = Channel.CreateBounded<AuditEvent>(new BoundedChannelOptions(_capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public void Enqueue(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (_channel.Writer.TryWrite(auditEvent))
        {
            return;
        }

        if (_stopping)
        {
            McpLog.AccessAuditAfterStop(_logger);
            return;
        }

        RecordQueueFullDrop();
    }

    public ValueTask EnqueueAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (_channel.Writer.TryWrite(auditEvent))
        {
            return ValueTask.CompletedTask;
        }

        if (_stopping)
        {
            McpLog.AccessAuditAfterStop(_logger);
            return ValueTask.CompletedTask;
        }

        if (_backpressureTimeout == TimeSpan.Zero)
        {
            RecordQueueFullDrop();
            return ValueTask.CompletedTask;
        }

        return EnqueueWithBackpressureAsync(auditEvent, cancellationToken);
    }

    private async ValueTask EnqueueWithBackpressureAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        using var backpressure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        backpressure.CancelAfter(_backpressureTimeout);

        try
        {
            await _channel.Writer.WriteAsync(auditEvent, backpressure.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            McpLog.AccessAuditAfterStop(_logger);
        }
        catch (OperationCanceledException) when (_stopping)
        {
            McpLog.AccessAuditAfterStop(_logger);
        }
        catch (OperationCanceledException)
        {
            RecordQueueFullDrop();
        }
    }

    private void RecordQueueFullDrop()
    {
        var dropped = Interlocked.Increment(ref _dropped);
        McpTelemetry.AccessAuditDroppedCount.Add(1, new KeyValuePair<string, object?>("reason", "queue_full"));

        // The first drop and every doubling after it, so sustained overload stays visible
        // without one log line per dropped record.
        if ((dropped & (dropped - 1)) == 0)
        {
            McpLog.AccessAuditDropped(_logger, dropped, _capacity);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        // Completing the writer ends the drain loop once the queue is empty, so records
        // accepted before shutdown are still written.
        _stopping = true;
        _channel.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    // Runs until StopAsync completes the writer, not until the stopping token fires, so the
    // queue is drained rather than abandoned; the host's shutdown timeout still bounds the wait.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = _channel.Reader;
        var batch = new List<AuditEvent>(MaxBatchSize);
        while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            while (batch.Count < MaxBatchSize && reader.TryRead(out var auditEvent))
            {
                batch.Add(auditEvent);
            }

            await WriteAsync(batch.ToArray()).ConfigureAwait(false);
            batch.Clear();
        }
    }

    private async Task WriteAsync(AuditEvent[] batch)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IAuditLog>() is { } auditLog)
            {
                await auditLog.RecordBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Add(ref _dropped, batch.Length);
            McpTelemetry.AccessAuditDroppedCount.Add(
                batch.Length,
                new KeyValuePair<string, object?>("reason", "batch_write_failed"));
            McpLog.AccessAuditBatchFailed(_logger, batch.Length, ex);
        }
    }
}
