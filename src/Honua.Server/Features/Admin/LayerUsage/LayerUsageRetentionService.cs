// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.LayerUsage;

// Runs while sampling is off too, so rows from an earlier period still expire. Between two sweeps the
// table can pass the row limit by at most what the servers' recorders write in one interval.
internal sealed partial class LayerUsageRetentionService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<LayerUsageRetentionService> logger) : BackgroundService
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

    public override Task StopAsync(CancellationToken cancellationToken)
        => LayerUsageShutdown.TryFinishAsync(() => base.StopAsync(cancellationToken), LayerUsageShutdown.Limit, cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, timeProvider, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(SweepInterval, timeProvider);
            do
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var history = scope.ServiceProvider.GetRequiredService<LayerUsageHistory>();
            var removed = await history.PruneAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                LogSwept(logger, removed);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogSweepFailed(logger, ex);
        }
    }

    [LoggerMessage(
        EventId = 7352,
        Level = LogLevel.Information,
        Message = "Layer usage retention removed {RemovedCount} sample(s).")]
    private static partial void LogSwept(ILogger logger, int removedCount);

    [LoggerMessage(
        EventId = 7353,
        Level = LogLevel.Warning,
        Message = "Layer usage retention failed; the next sweep retries.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
