// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Honua.Migration;

internal sealed partial class MigrationBatchBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MigrationBatchLeadership _leadership;
    private readonly ILogger<MigrationBatchBackgroundService> _logger;
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(5);

    public MigrationBatchBackgroundService(
        IServiceScopeFactory scopeFactory,
        MigrationBatchLeadership leadership,
        ILogger<MigrationBatchBackgroundService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _leadership = leadership ?? throw new ArgumentNullException(nameof(leadership));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.ServiceStarting(_logger, _leadership.Election.InstanceId);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_pollInterval, stoppingToken).ConfigureAwait(false);

                    var isLeader = await _leadership.Election.TryAcquireLeadershipAsync(stoppingToken).ConfigureAwait(false);
                    if (!isLeader)
                    {
                        continue;
                    }

                    await _leadership.RunWhileLeaderAsync(AdvanceActiveBatchesAsync, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                // Intentionally generic: this is a long-running background polling loop; a
                // single failed tick must not kill the host — log and keep polling.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.AdvanceLoopError(_logger, ex);
                }
            }
        }
        finally
        {
            await _leadership.Election.ReleaseLeadershipAsync(CancellationToken.None).ConfigureAwait(false);
        }

        Log.ServiceStopped(_logger, _leadership.Election.InstanceId);
    }

    private async Task AdvanceActiveBatchesAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();

        var catalog = scope.ServiceProvider.GetService<IMigrationBatchRunCatalog>();
        var orchestrator = scope.ServiceProvider.GetService<IMigrationBatchOrchestrator>();
        if (catalog is null || orchestrator is null)
        {
            return;
        }

        var activeIds = await catalog.GetActiveBatchIdsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var batchId in activeIds)
        {
            try
            {
                await orchestrator.AdvanceAsync(batchId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // Intentionally generic: one failed batch must not stop the others in this
            // tick — log and continue advancing the remaining active batches.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.BatchAdvanceError(_logger, batchId, ex);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(7984, LogLevel.Information, "Migration batch background service starting (instance: {InstanceId})")]
        public static partial void ServiceStarting(ILogger logger, string instanceId);

        [LoggerMessage(7985, LogLevel.Information, "Migration batch background service stopped (instance: {InstanceId})")]
        public static partial void ServiceStopped(ILogger logger, string instanceId);

        [LoggerMessage(7986, LogLevel.Error, "Error in migration batch advance loop")]
        public static partial void AdvanceLoopError(ILogger logger, Exception exception);

        [LoggerMessage(7987, LogLevel.Warning, "Failed to advance migration batch {BatchId}")]
        public static partial void BatchAdvanceError(ILogger logger, string batchId, Exception exception);
    }
}
