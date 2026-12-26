// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Infrastructure.AuditLog.Export;

// Forwards persisted audit events to enabled AuditLog:Export sinks without blocking or failing the
// audited request. Each sink has its own bounded queue so one slow or unreachable destination cannot
// stall the others. Delivery is best-effort with retries per AuditLog:Export:Dispatch; dropped and
// dead-lettered counts are exposed through logs and the audit-export health check.
internal sealed partial class AuditExportBackgroundService : BackgroundService
{
    internal const int QueuedEventCapacity = 1024;
    internal const int MaxBatchSize = 64;
    private static readonly TimeSpan CancelledSendGrace = TimeSpan.FromSeconds(1);

    private readonly SinkQueue[] _queues;
    private readonly AuditExportDispatcher _dispatcher;
    private readonly ILogger<AuditExportBackgroundService> _logger;
    private readonly CancellationTokenSource _shutdownDrain = new();
    private bool _drainLimitStarted;

    public AuditExportBackgroundService(
        IEnumerable<IAuditSink> sinks,
        AuditExportDispatcher dispatcher,
        ILogger<AuditExportBackgroundService> logger)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        _queues = [.. sinks.Select(static sink => new SinkQueue(sink))];
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal TimeSpan ShutdownDrainLimit { get; set; } = TimeSpan.FromSeconds(5);

    public bool HasSinks => _queues.Length > 0;

    public long DroppedCount => _queues.Sum(static q => Interlocked.Read(ref q.DroppedCount));

    public long DeadLetteredCount => _queues.Sum(static q => Interlocked.Read(ref q.DeadLetteredCount));

    public IReadOnlyDictionary<string, object> BuildHealthData()
    {
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sinks"] = _queues.Length,
            ["dropped_events"] = DroppedCount,
            ["dead_lettered_events"] = DeadLetteredCount,
        };
        return data;
    }

    public void Enqueue(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        foreach (var queue in _queues)
        {
            if (!queue.Events.Writer.TryWrite(auditEvent))
            {
                RecordDrop(queue, 1);
            }
        }
    }

    public void EnqueueBatch(IReadOnlyList<AuditEvent> auditEvents)
    {
        ArgumentNullException.ThrowIfNull(auditEvents);
        foreach (var auditEvent in auditEvents)
        {
            Enqueue(auditEvent);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var queue in _queues)
        {
            queue.Events.Writer.TryComplete();
        }

        if (!Interlocked.Exchange(ref _drainLimitStarted, true))
        {
            _shutdownDrain.CancelAfter(ShutdownDrainLimit);
        }

        using var stopLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stopLimit.CancelAfter(ShutdownDrainLimit + CancelledSendGrace);
        try
        {
            await base.StopAsync(stopLimit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Shutdown drain limit elapsed; remaining queued events are lost from export only.
        }
    }

    public override void Dispose()
    {
        _shutdownDrain.Cancel();
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(_queues.Select(queue => ForwardAsync(queue, _shutdownDrain.Token)));

    private async Task ForwardAsync(SinkQueue queue, CancellationToken drainToken)
    {
        await foreach (var first in queue.Events.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var batch = DrainBatch(queue.Events.Reader, first);
            if (drainToken.IsCancellationRequested)
            {
                RecordDrop(queue, batch.Count);
                continue;
            }

            try
            {
                var result = await _dispatcher.DispatchAsync(queue.Sink, batch, drainToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    Interlocked.Add(ref queue.DeadLetteredCount, batch.Count);
                    LogDeliveryFailed(_logger, batch.Count, queue.Sink.SinkType, result.Error ?? string.Empty);
                }
            }
            catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
            {
                RecordDrop(queue, batch.Count);
            }
        }
    }

    private static List<AuditEvent> DrainBatch(ChannelReader<AuditEvent> reader, AuditEvent first)
    {
        var batch = new List<AuditEvent> { first };
        while (batch.Count < MaxBatchSize && reader.TryRead(out var next))
        {
            batch.Add(next);
        }

        return batch;
    }

    private void RecordDrop(SinkQueue queue, int count)
    {
        var total = Interlocked.Add(ref queue.DroppedCount, count);
        var previous = total - count;
        if (ShouldLogDrop(previous, total))
        {
            LogEventsDropped(_logger, total, queue.Sink.SinkType);
        }
    }

    // Log the first drop and every time the cumulative total crosses a power-of-two boundary.
    private static bool ShouldLogDrop(long previous, long total)
        => previous == 0 || (previous ^ total) >= previous;

    private sealed class SinkQueue(IAuditSink sink)
    {
        public IAuditSink Sink => sink;

        public Channel<AuditEvent> Events { get; } = Channel.CreateBounded<AuditEvent>(
            new BoundedChannelOptions(QueuedEventCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public long DroppedCount;
        public long DeadLetteredCount;
    }

    [LoggerMessage(
        EventId = 7360,
        Level = LogLevel.Warning,
        Message = "{DroppedCount} audit event(s) were dropped before export to {SinkType} because the bounded export queue was full or shutdown drained.")]
    private static partial void LogEventsDropped(ILogger logger, long droppedCount, string sinkType);

    [LoggerMessage(
        EventId = 7361,
        Level = LogLevel.Warning,
        Message = "Audit export delivery of {EventCount} event(s) to {SinkType} failed: {Error}")]
    private static partial void LogDeliveryFailed(
        ILogger logger,
        int eventCount,
        string sinkType,
        string error);
}

internal sealed class ExportingAuditLog(IAuditLog inner, AuditExportBackgroundService exporter) : IAuditLog
{
    public bool IsPersisted => inner.IsPersisted;

    public async Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var auditId = await inner.RecordAsync(auditEvent, cancellationToken).ConfigureAwait(false);
        if (auditId is not null)
        {
            exporter.Enqueue(auditEvent);
        }

        return auditId;
    }

    public async Task RecordBatchAsync(IReadOnlyList<AuditEvent> auditEvents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvents);
        await inner.RecordBatchAsync(auditEvents, cancellationToken).ConfigureAwait(false);
        exporter.EnqueueBatch(auditEvents);
    }
}

internal sealed class AuditExportHealthCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var exporter = services.GetService<AuditExportBackgroundService>();
        if (exporter is not { HasSinks: true })
        {
            return Task.FromResult(HealthCheckResult.Healthy("Audit export is disabled or has no enabled sinks."));
        }

        var data = exporter.BuildHealthData();
        var dropped = exporter.DroppedCount;
        var deadLettered = exporter.DeadLetteredCount;
        if (dropped > 0 || deadLettered > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Audit export has dropped {dropped} event(s) and dead-lettered {deadLettered} event(s) since startup.",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy("Audit export queues are healthy.", data));
    }
}
