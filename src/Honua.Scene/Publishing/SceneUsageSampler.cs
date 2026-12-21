// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Scene;

// Metric collection is synchronous and frequent, so the gauges report the usage last sampled here.
internal sealed partial class SceneUsageSampler(
    ISceneJobLedger ledger,
    TimeProvider clock,
    ILogger<SceneUsageSampler> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await SampleAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown interrupts a pending timer or read.
        }
    }

    internal async Task SampleAsync(CancellationToken cancellationToken)
    {
        try
        {
            SceneJobMetrics.ReportUsage(await ledger.ReadUsageAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            SceneJobMetrics.ReportUsage(null);
            LogSampleFailed(logger, ex);
        }
    }

    [LoggerMessage(EventId = 8533, Level = LogLevel.Warning,
        Message = "Scene usage could not be sampled; stored-scene metrics are missing until the next sample succeeds.")]
    private static partial void LogSampleFailed(ILogger logger, Exception exception);
}
