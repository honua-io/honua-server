// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.ControlPlane;

// Drives the sweep where no in-process timer runs, such as a serverless host.
internal sealed class JobStoreRetentionScheduledTickHandler(
    JobStoreRetentionSweeper sweeper,
    SharedStateRetentionSweeper sharedState,
    ILogger<JobStoreRetentionScheduledTickHandler>? logger = null) : IScheduledTickHandler
{
    private readonly ILogger _logger = logger ?? NullLogger<JobStoreRetentionScheduledTickHandler>.Instance;

    public ScheduledTickKind Kind => ScheduledTickKind.JobStoreRetention;

    public async Task RunTickAsync(CancellationToken cancellationToken = default)
    {
        await JobStoreRetentionSweepService.RunJobStoreSweepAsync(sweeper, _logger, cancellationToken)
            .ConfigureAwait(false);
        await JobStoreRetentionSweepService.RunSharedStateSweepAsync(sharedState, _logger, cancellationToken)
            .ConfigureAwait(false);
    }
}

// Deletes expired rows from every shared-state store, one bounded batch at a time.
internal sealed partial class SharedStateRetentionSweeper(
    IEnumerable<IExpiredRowSweep> stores,
    IOptions<JobStoreOptions> options,
    ILogger<SharedStateRetentionSweeper>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<SharedStateRetentionSweeper>.Instance;

    public async Task<long> SweepAsync(CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, options.Value.RetentionSweepBatchSize);
        long removed = 0;
        foreach (var store in stores)
        {
            removed += await SweepStoreAsync(store, batchSize, cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    private async Task<long> SweepStoreAsync(IExpiredRowSweep store, int batchSize, CancellationToken cancellationToken)
    {
        long removed = 0;
        try
        {
            int removedInBatch;
            do
            {
                removedInBatch = await store.DeleteExpiredAsync(batchSize, cancellationToken).ConfigureAwait(false);
                removed += removedInBatch;
            }
            while (removedInBatch == batchSize);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // One failing table must not starve retention sweeps for remaining shared-state stores.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogStoreSweepFailed(_logger, store.GetType().Name, exception);
        }

        return removed;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shared state retention sweep failed for store {StoreType}; continuing remaining stores.")]
    private static partial void LogStoreSweepFailed(ILogger logger, string storeType, Exception exception);
}

internal sealed partial class JobStoreRetentionSweepService(
    JobStoreRetentionSweeper sweeper,
    SharedStateRetentionSweeper sharedState,
    IOptions<JobStoreOptions> options,
    ILogger<JobStoreRetentionSweepService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(options.Value.RetentionSweepInterval);
            do
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown ends the sweep loop.
        }
    }

    internal async Task SweepOnceAsync(CancellationToken stoppingToken)
    {
        await RunJobStoreSweepAsync(sweeper, logger, stoppingToken).ConfigureAwait(false);
        await RunSharedStateSweepAsync(sharedState, logger, stoppingToken).ConfigureAwait(false);
    }

    internal static async Task RunJobStoreSweepAsync(
        JobStoreRetentionSweeper sweeper,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var removed = await sweeper.SweepAsync(cancellationToken).ConfigureAwait(false);
            if (removed.Total > 0)
            {
                LogSweepRemoved(logger, removed.Jobs, removed.LogStreams, removed.ResultPackages, removed.Leases);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // One failed sweep must not stop the host or block shared-state retention; the next interval retries.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogSweepFailed(logger, exception);
        }
    }

    internal static async Task RunSharedStateSweepAsync(
        SharedStateRetentionSweeper sharedState,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var sharedStateRows = await sharedState.SweepAsync(cancellationToken).ConfigureAwait(false);
            if (sharedStateRows > 0)
            {
                LogSharedStateRemoved(logger, sharedStateRows);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // One failed sweep must not stop the host; the next interval retries.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogSharedStateSweepFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention sweep removed {Rows} expired shared state row(s).")]
    private static partial void LogSharedStateRemoved(ILogger logger, long rows);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Job store retention sweep removed {Jobs} job(s), {LogStreams} log stream(s), {ResultPackages} result package(s) and {Leases} lease(s).")]
    private static partial void LogSweepRemoved(ILogger logger, long jobs, long logStreams, long resultPackages, long leases);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Job store retention sweep failed; it runs again at the next interval.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shared state retention sweep failed; it runs again at the next interval.")]
    private static partial void LogSharedStateSweepFailed(ILogger logger, Exception exception);
}
