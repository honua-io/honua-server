// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Core.Features.Infrastructure.Hosting;

public interface IPeriodicMaintenance
{
    Task RunOnceAsync(CancellationToken cancellationToken = default);
}

// Runs the maintenance in a scope of its own on every tick. A failed run is reported and the next tick retries it.
public abstract class PeriodicMaintenanceService<TMaintenance>(IServiceScopeFactory scopeFactory) : BackgroundService
    where TMaintenance : IPeriodicMaintenance
{
    private static readonly TimeSpan _defaultInterval = TimeSpan.FromSeconds(30);

    protected virtual TimeSpan Interval => _defaultInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown interrupts both the timer and a run in progress.
        }
    }

    protected abstract void ReportFailure(Exception exception);

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TMaintenance>().RunOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        // Report internal timeouts or non-shutdown cancellations and retry on the next tick;
        // let host shutdown cancellation propagate so ExecuteAsync can exit cleanly.
        catch (Exception exception) when (exception is not OutOfMemoryException
            && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            ReportFailure(exception);
        }
    }
}
