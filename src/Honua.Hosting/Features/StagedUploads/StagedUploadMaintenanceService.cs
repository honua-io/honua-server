// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

internal sealed partial class StagedUploadMaintenanceService(
    IServiceScopeFactory scopeFactory,
    IServiceProviderIsService registrations,
    ILogger<StagedUploadMaintenanceService> logger) : BackgroundService
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!registrations.SupportsStagedUploads())
        {
            return;
        }

        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown interrupts both the timer and a sweep in progress.
        }
    }

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<StagedUploadMaintenance>().RunOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            MaintenanceFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 5651, Level = LogLevel.Warning,
        Message = "Staged upload maintenance failed with {FailureType}; the next sweep retries it.")]
    private static partial void MaintenanceFailed(ILogger logger, string failureType);
}
