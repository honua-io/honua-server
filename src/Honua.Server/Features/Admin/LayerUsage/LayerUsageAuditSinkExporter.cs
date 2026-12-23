// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Observability.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

// Forwards stored samples to the destinations configured under AuditLog:Export. Each destination has
// its own queue, so a slow or unreachable one does not hold back the others. Delivery is best effort:
// a batch that a destination refuses, or that finds its queue full, stays readable through the usage
// export route until retention removes it.
internal sealed partial class LayerUsageAuditSinkExporter : BackgroundService
{
    internal const int QueuedBatchCapacity = 20;
    internal const string UsageAction = "layer.usage.sample";
    internal const string LayerResourceType = "layer";

    // Lets a destination that honours cancellation finish counting what it did not send.
    private static readonly TimeSpan CancelledSendGrace = TimeSpan.FromSeconds(1);

    private readonly SinkQueue[] _queues;
    private readonly AuditExportDispatcher _dispatcher;
    private readonly IOptionsMonitor<LayerUsageOptions> _options;
    private readonly ILogger<LayerUsageAuditSinkExporter> _logger;
    private readonly CancellationTokenSource _shutdownDrain = new();

    public LayerUsageAuditSinkExporter(
        IEnumerable<IAuditSink> sinks,
        AuditExportDispatcher dispatcher,
        IOptionsMonitor<LayerUsageOptions> options,
        ILogger<LayerUsageAuditSinkExporter> logger)
    {
        _queues = [.. sinks.Select(static sink => new SinkQueue(sink))];
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal TimeSpan ShutdownDrainLimit { get; set; } = LayerUsageShutdown.Limit;

    public void Enqueue(LayerUsageRecord[] storedBatch)
    {
        if (_options.ReadOrNull() is not { ExportToAuditSinks: true })
        {
            return;
        }

        foreach (var queue in _queues)
        {
            if (!queue.Batches.Writer.TryWrite(storedBatch))
            {
                CountNotForwarded(queue, storedBatch.Length);
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var queue in _queues)
        {
            queue.Batches.Writer.TryComplete();
        }

        _shutdownDrain.CancelAfter(ShutdownDrainLimit);
        return LayerUsageShutdown.TryFinishAsync(
            () => base.StopAsync(cancellationToken), ShutdownDrainLimit + CancelledSendGrace, cancellationToken);
    }

    public override void Dispose()
    {
        _shutdownDrain.Dispose();
        base.Dispose();
    }

    // Ends when StopAsync completes the queues, not when the stopping token fires, so batches accepted
    // before shutdown are still sent within the drain limit.
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(_queues.Select(queue => ForwardAsync(queue, _shutdownDrain.Token)));

    private async Task ForwardAsync(SinkQueue queue, CancellationToken drainToken)
    {
        await foreach (var batch in queue.Batches.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (drainToken.IsCancellationRequested)
            {
                CountNotForwarded(queue, batch.Length);
                continue;
            }

            try
            {
                await SendAsync(queue.Sink, Array.ConvertAll(batch, ToAuditEvent), drainToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
            {
                CountNotForwarded(queue, batch.Length);
            }
        }
    }

    private async Task SendAsync(IAuditSink sink, AuditEvent[] events, CancellationToken cancellationToken)
    {
        var result = await _dispatcher.SendAsync(sink, events, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            LogDeliveryFailed(_logger, events.Length, sink.SinkType, result.Error ?? string.Empty);
        }
    }

    private void CountNotForwarded(SinkQueue queue, int count)
    {
        if (queue.NotForwarded.AddAndGetTotalToLog(count) is { } total)
        {
            LogNotForwarded(_logger, total, queue.Sink.SinkType);
        }
    }

    private sealed class SinkQueue(IAuditSink sink)
    {
        public IAuditSink Sink => sink;

        public Channel<LayerUsageRecord[]> Batches { get; } = Channel.CreateBounded<LayerUsageRecord[]>(
            new BoundedChannelOptions(QueuedBatchCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public LayerUsageDropCounter NotForwarded { get; } = new();
    }

    internal static AuditEvent ToAuditEvent(LayerUsageRecord record) => new()
    {
        Timestamp = record.Timestamp,
        EventType = AuditEventType.DataExport,
        Actor = record.CallerId,
        ActorType = record.CallerType,
        ResourceType = LayerResourceType,
        ResourceId = string.Join(',', record.LayerIds),
        Action = UsageAction,
        Outcome = record.StatusCode switch
        {
            StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden => AuditOutcome.Denied,
            _ when record.IsError => AuditOutcome.Failure,
            _ => AuditOutcome.Success,
        },
        CorrelationId = record.SampleId.ToString("D", CultureInfo.InvariantCulture),
        Details = JsonSerializer.Serialize(record, LayerUsageJsonContext.Default.LayerUsageRecord),
    };

    [LoggerMessage(
        EventId = 7354,
        Level = LogLevel.Warning,
        Message = "{SampleCount} stored layer usage sample(s) were not forwarded to {SinkType} since this server started because it could not keep up.")]
    private static partial void LogNotForwarded(ILogger logger, long sampleCount, string sinkType);

    [LoggerMessage(
        EventId = 7355,
        Level = LogLevel.Warning,
        Message = "Forwarding {SampleCount} layer usage sample(s) to {SinkType} failed: {Error}")]
    private static partial void LogDeliveryFailed(ILogger logger, int sampleCount, string sinkType, string error);
}
