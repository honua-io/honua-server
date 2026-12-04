// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Features.Admin;

// Feature edits reach stored layer and service extents within one pass interval. Recomputing in
// the edit transaction would scan the layer on every write and serialize editors on the layer's
// catalog row; one pass per interval recomputes each edited layer once, however many edits it had.
internal sealed partial class EditedLayerExtentRefreshService(
    IServiceScopeFactory scopeFactory,
    ILogger<EditedLayerExtentRefreshService> logger) : BackgroundService
{
    internal static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PassInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RefreshOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRefreshFailed(logger, ex);
            }
        }
    }

    internal async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var connectionString = services.GetRequiredService<IDatabaseConnectionProvider>().GetConnectionString();
        var refreshed = await services.GetRequiredService<ILayerPublishingService>()
            .RefreshEditedLayerExtentsAsync(connectionString, cancellationToken)
            .ConfigureAwait(false);
        foreach (var service in refreshed)
        {
            await ServiceCatalogCacheEviction.EvictAsync(
                    services,
                    new ServiceCatalogChange(service.ServiceName, service.Layers.Select(layer => layer.StorageLayerId)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 9917, Level = LogLevel.Warning, Message = "Refreshing layer extents after feature edits failed")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);
}
