// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.FileImport.Services;

// Keeps the in-process runner's job leases alive, fails jobs a stopped server left behind, and on a
// graceful stop ends this server's own jobs with a terminal status. A durable runner recovers its jobs itself.
// A host that composes the data services without import progress tracking has no in-process jobs to recover.
internal sealed partial class InProcessImportJobRecoveryService(
    IServiceProvider services,
    ILogger<InProcessImportJobRecoveryService> logger) : BackgroundService
{
    // Resolved when the host starts: by the time it stops, its service provider may already be disposed.
    private UniversalImportJobService? _jobs;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _jobs = services.GetService<IUniversalProgressStore>() is null ? null : services.GetRequiredService<UniversalImportJobService>();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_jobs is not { Leases: { } leases } jobs || services.GetService<IBackgroundImportRunnerInfo>() is { IsDurable: true })
        {
            return;
        }

        using var timer = new PeriodicTimer(leases.RenewInterval);
        do
        {
            try
            {
                await jobs.RenewLeasesAsync(stoppingToken).ConfigureAwait(false);
                var failed = await jobs.FailAbandonedJobsAsync(stoppingToken).ConfigureAwait(false);
                if (failed > 0)
                {
                    Log.AbandonedJobsFailed(logger, failed);
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                // A store outage must not stop the loop; the next tick retries.
                Log.RecoveryTickFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_jobs is { } jobs)
        {
            await jobs.InterruptRunningJobsAsync(cancellationToken).ConfigureAwait(false);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private static partial class Log
    {
        [LoggerMessage(7435, LogLevel.Warning, "Marked {Count} import job(s) left by a stopped server as failed")]
        public static partial void AbandonedJobsFailed(ILogger logger, int count);

        [LoggerMessage(7436, LogLevel.Warning, "Import job recovery tick failed")]
        public static partial void RecoveryTickFailed(ILogger logger, Exception exception);
    }
}
