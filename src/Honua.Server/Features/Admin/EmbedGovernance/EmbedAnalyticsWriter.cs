// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.EmbedGovernance.Abstractions;

namespace Honua.Server.Features.Admin.EmbedGovernance;

// Writes queued embed analytics to the system database off the request path, and drains the queue on shutdown.
// A host without a system database keeps analytics in memory and has nothing to write.
internal sealed partial class EmbedAnalyticsWriter(
    IEmbedAnalyticsStore store,
    ILogger<EmbedAnalyticsWriter> logger) : BackgroundService
{
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(5);

    // Shutdown stops the wait, never a write in flight: cancelling it would lose events already dequeued.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store is not PostgresEmbedAnalyticsStore queue)
        {
            return;
        }

        try
        {
            while (await queue.WaitForQueuedEventsAsync(stoppingToken).ConfigureAwait(false))
            {
                if (await WriteBatchAsync(queue, CancellationToken.None).ConfigureAwait(false) is null)
                {
                    await Task.Delay(PauseAfterFailure, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown ends the loop; StopAsync drains what is left.
        }
    }

    // Drains until a batch comes back empty or fails, or the host's shutdown timeout ends it. A write loop still
    // running past that timeout keeps the queue to itself, since the queue has a single reader.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (store is not PostgresEmbedAnalyticsStore queue || ExecuteTask is { IsCompleted: false })
        {
            return;
        }

        try
        {
            int? written;
            do
            {
                written = await WriteBatchAsync(queue, cancellationToken).ConfigureAwait(false);
            }
            while (written > 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The remaining events are lost when the host stops waiting.
        }
    }

    // The number of events written, or null when the batch could not be written and was discarded.
    private async Task<int?> WriteBatchAsync(PostgresEmbedAnalyticsStore queue, CancellationToken cancellationToken)
    {
        try
        {
            return await queue.WriteQueuedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogWriteFailed(logger, exception);
            return null;
        }
        finally
        {
            var dropped = queue.TakeDroppedCount();
            if (dropped > 0)
            {
                LogEventsDropped(logger, dropped, PostgresEmbedAnalyticsStore.QueueCapacity);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Embed analytics batch could not be written and was discarded.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Dropped {Events} embed analytics event(s) because the write queue held {Capacity} events.")]
    private static partial void LogEventsDropped(ILogger logger, long events, int capacity);
}
