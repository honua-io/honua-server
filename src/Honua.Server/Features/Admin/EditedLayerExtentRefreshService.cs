// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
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

    // Resolved per pass, so a host without database or configuration services still starts.
    private static string MetadataEnvironment(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        return configuration["Metadata:Environment"] ?? configuration["Environment"] ?? "default";
    }

    internal async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var connectionString = services.GetRequiredService<IDatabaseConnectionProvider>().GetConnectionString();
        var refreshed = await services.GetRequiredService<ILayerPublishingService>()
            .RefreshEditedLayerExtentsAsync(connectionString, MetadataEnvironment(services), cancellationToken)
            .ConfigureAwait(false);
        foreach (var service in refreshed.Where(static service => service.ServedExtentChanged))
        {
            await EvictServiceCatalogAsync(services, service, cancellationToken).ConfigureAwait(false);
        }
    }

    // The extents are already committed, so one service's failed eviction must not skip the rest.
    private async Task EvictServiceCatalogAsync(
        IServiceProvider services, LayerExtentRefreshResult service, CancellationToken cancellationToken)
    {
        try
        {
            await ServiceCatalogCacheEviction.EvictAfterEditAsync(
                    services,
                    new ServiceCatalogChange(
                        service.ServiceExtentUpdated ? service.ServiceName : null, service.Layers.Select(layer => layer.StorageLayerId)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEvictionFailed(logger, service.ServiceName, ex);
        }
    }

    [LoggerMessage(EventId = 9917, Level = LogLevel.Warning, Message = "Refreshing layer extents after feature edits failed")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 9918, Level = LogLevel.Warning, Message = "Evicting cached catalog responses for service {ServiceName} after an extent refresh failed")]
    private static partial void LogEvictionFailed(ILogger logger, string serviceName, Exception exception);
}
