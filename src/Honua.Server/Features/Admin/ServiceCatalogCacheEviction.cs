// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Infrastructure.Caching;

namespace Honua.Server.Features.Admin;

internal sealed record ServiceCatalogChange(string? ServiceName, IEnumerable<int> LayerIds);

// Evicts what a service's catalog and layers were served from: per-layer feature caches, origin
// response copies, the CDN and promoted exports.
internal static class ServiceCatalogCacheEviction
{
    public static async Task EvictAsync(IServiceProvider services, ServiceCatalogChange change, CancellationToken cancellationToken)
    {
        var layerIds = change.LayerIds.Where(layerId => layerId > 0).Distinct().ToArray();
        if (services.GetService<IFeatureCacheManager>() is { } featureCacheManager)
        {
            foreach (var layerId in layerIds)
            {
                featureCacheManager.InvalidateLayerCache(layerId);
            }
        }

        if (services.GetService<OutputCacheInvalidationService>() is { } cacheInvalidator)
        {
            await cacheInvalidator.InvalidateServiceCatalogAsync(change.ServiceName, layerIds, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task EvictAfterEditAsync(IServiceProvider services, ServiceCatalogChange change, CancellationToken cancellationToken)
    {
        var layerIds = change.LayerIds.Where(layerId => layerId > 0).Distinct().ToArray();
        if (services.GetService<IFeatureCacheManager>() is { } featureCacheManager)
        {
            foreach (var layerId in layerIds)
            {
                featureCacheManager.InvalidateLayerCache(layerId);
            }
        }

        if (services.GetService<OutputCacheInvalidationService>() is { } cacheInvalidator)
        {
            await cacheInvalidator.InvalidateEditedServiceCatalogAsync(change.ServiceName, layerIds, cancellationToken).ConfigureAwait(false);
        }
    }
}
