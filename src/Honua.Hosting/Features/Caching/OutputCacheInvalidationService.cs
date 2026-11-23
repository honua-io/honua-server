// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.OutputCaching;

using Honua.Infrastructure.SharedCaching;

namespace Honua.Infrastructure.Caching;

internal sealed partial class OutputCacheInvalidationService : IQueryResponseCacheInvalidator
{
    private readonly IOutputCacheStore? _cacheStore;
    private readonly IResponseCache? _responseCache;
    private readonly ICacheService? _metadataCache;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICacheRefreshCoordinator? _refreshCoordinator;
    private readonly ILogger<OutputCacheInvalidationService> _logger;
    private readonly CdnInvalidationService? _cdnInvalidation;
    private readonly MetadataDocumentByteCache? _metadataDocumentCache;

    public OutputCacheInvalidationService(
        IOutputCacheStore? cacheStore,
        IResponseCache? responseCache,
        ICacheService? metadataCache,
        IServiceScopeFactory scopeFactory,
        ICacheRefreshCoordinator? refreshCoordinator,
        ILogger<OutputCacheInvalidationService> logger,
        CdnInvalidationService? cdnInvalidation = null)
    {
        _cdnInvalidation = cdnInvalidation;
        _cacheStore = cacheStore;
        _responseCache = responseCache;
        _metadataCache = metadataCache;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _refreshCoordinator = refreshCoordinator;
        _logger = logger;
        using var scope = _scopeFactory.CreateScope();
        _metadataDocumentCache = scope.ServiceProvider.GetService<MetadataDocumentByteCache>();
    }

    public async Task InvalidateStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        await EvictStorageLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(serviceId: null, [storageLayerId], cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        await EvictTagsAsync(LayerTags(storageLayerId), cancellationToken).ConfigureAwait(false);
        var snapshot = await ReadStorageInvalidationSnapshotAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            await InvalidateQueryResponsesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        var publications = PublicationsEditedWithStorageLayer(snapshot, storageLayerId).ToArray();
        foreach (var publication in publications.DistinctBy(static publication => (publication.ServiceId, publication.LayerIndex)))
        {
            if (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
            {
                await EvictLayerAsync(service.Metadata.Name, publication.LayerIndex, cancellationToken).ConfigureAwait(false);
            }
        }
        var collectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var publication in publications)
        {
            AddPublicationCollectionAliases(collectionIds, publication, snapshot.ResolveResource(publication));
        }
        await Task.WhenAll(collectionIds.Select(collectionId => EvictCollectionAsync(collectionId, cancellationToken)))
            .ConfigureAwait(false);
    }

    // The in-process eviction and the CDN purge of a storage edit must reach the same publications, including those that name
    // their storage only through their resource or their layer index.
    private static IEnumerable<MetadataV2Layer> PublicationsEditedWithStorageLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => snapshot.Graph.Publications.Where(publication =>
            snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, snapshot.ResolveResource(publication)) == storageLayerId);

    private static string[] LayerTags(int layerId)
        => [$"layer:{layerId}", "service-metadata", "stac-metadata", "tiles", "layer-metadata", "layer-styles", "terrain", "ogc-maps", "ogc-styles"];

    public async Task InvalidateLayerAsync(string? serviceId, int? serviceLayerIndex, CancellationToken cancellationToken)
    {
        await EvictLayerAsync(serviceId, serviceLayerIndex, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(
            serviceId,
            serviceLayerIndex.HasValue ? [serviceLayerIndex.Value] : null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictLayerAsync(string? serviceId, int? serviceLayerIndex, CancellationToken cancellationToken)
    {
        var normalizedServiceIds = await ResolveLayerServiceIdsAsync(serviceId, serviceLayerIndex, cancellationToken).ConfigureAwait(false);
        var ogcCollectionIds = serviceLayerIndex.HasValue
            ? await ResolveLayerCollectionIdsAsync(serviceId, serviceLayerIndex.Value, cancellationToken).ConfigureAwait(false)
            : [];
        var tags = new List<string>();
        var responsePatterns = new List<string>();

        foreach (var normalizedServiceId in normalizedServiceIds)
        {
            tags.Add($"service:{normalizedServiceId}");
        }

        if (serviceLayerIndex.HasValue)
        {
            tags.AddRange(LayerTags(serviceLayerIndex.Value));
            responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(serviceLayerIndex.Value));
            responsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(serviceLayerIndex.Value));
            foreach (var ogcCollectionId in ogcCollectionIds)
            {
                tags.Add($"collection:{ogcCollectionId.Trim().ToLowerInvariant()}");
                responsePatterns.Add(ResponseCacheUtilities.BuildOgcCollectionPattern(ogcCollectionId));
                if (int.TryParse(ogcCollectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var odataLayerId)
                    && odataLayerId != serviceLayerIndex.Value)
                {
                    responsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(odataLayerId));
                }
            }
        }

        if (serviceLayerIndex.HasValue)
        {
            foreach (var normalizedServiceId in normalizedServiceIds)
            {
                responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerServicePattern(normalizedServiceId));
                responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(normalizedServiceId, serviceLayerIndex.Value));
            }
        }

        tags.Add("ogc-metadata");
        tags.Add("ogc-tiles");
        tags.Add("ogc-maps");
        tags.Add("mvt-tiles");

        await Task.WhenAll(
            EvictTagsAsync(tags, cancellationToken),
            EvictResponseCacheAsync(responsePatterns, cancellationToken)).ConfigureAwait(false);
    }

    public async Task InvalidateCollectionAsync(string collectionId, CancellationToken cancellationToken)
    {
        await EvictCollectionAsync(collectionId, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictCollectionAsync(string collectionId, CancellationToken cancellationToken)
    {
        var collectionIds = await ResolveCollectionIdsAsync(collectionId, cancellationToken).ConfigureAwait(false);
        var tags = new List<string>
        {
            "ogc-metadata",
            "ogc-tiles",
            "ogc-maps",
            "mvt-tiles",
            "terrain"
        };
        foreach (var resolvedCollectionId in collectionIds)
        {
            tags.Add($"collection:{resolvedCollectionId.Trim().ToLowerInvariant()}");
        }

        var responsePatterns = collectionIds
            .Select(ResponseCacheUtilities.BuildOgcCollectionPattern)
            .ToList();

        await Task.WhenAll(
            EvictTagsAsync(tags, cancellationToken),
            EvictResponseCacheAsync(responsePatterns, cancellationToken)).ConfigureAwait(false);
    }

    public async Task InvalidateQueryResponsesAsync(CancellationToken cancellationToken = default)
    {
        InvalidateMetadataDocumentCache();
        await EvictResponseCacheAsync(
            [
                ResponseCacheUtilities.BuildFeatureServerPattern(),
                ResponseCacheUtilities.BuildOgcPattern(),
                ResponseCacheUtilities.BuildODataPattern(),
            ],
            cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(serviceId: null, layerIds: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task InvalidateOgcMetadataAsync(CancellationToken cancellationToken)
    {
        await EvictOgcMetadataAsync(cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task EvictOgcMetadataAsync(CancellationToken cancellationToken)
        => EvictTagsAsync(["ogc-metadata", "ogc-tiles", "ogc-maps"], cancellationToken);

    public Task InvalidateSceneAsync(string? sceneId, CancellationToken cancellationToken)
    {
        var tags = new List<string> { "scene" };
        if (!string.IsNullOrWhiteSpace(sceneId))
        {
            tags.Add($"scene:{sceneId.Trim().ToLowerInvariant()}");
        }
        return Task.WhenAll(EvictTagsAsync(tags, cancellationToken), InvalidateCdnForAdministrativeChangeAsync(cancellationToken));
    }

    public async Task InvalidateServiceCatalogAsync(
        string? serviceId,
        IEnumerable<int>? layerIds,
        CancellationToken cancellationToken)
    {
        var normalizedServiceId = string.IsNullOrWhiteSpace(serviceId)
            ? null
            : serviceId.Trim().ToLowerInvariant();
        var layerIdList = layerIds?
            .Distinct()
            .ToArray() ?? [];

        var tags = new List<string>
        {
            "service-directory",
            "service-metadata",
            "tiles",
            "layer-metadata",
            "layer-styles",
            "metadata",
            "ogc-metadata",
            "ogc-tiles",
            "ogc-maps",
            "stac-metadata",
            "mvt-tiles",
            "terrain"
        };

        if (!string.IsNullOrWhiteSpace(normalizedServiceId))
        {
            tags.Add($"service:{normalizedServiceId}");
        }

        var responsePatterns = new List<string>();
        if (!string.IsNullOrWhiteSpace(normalizedServiceId))
        {
            responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerServicePattern(normalizedServiceId));
        }

        foreach (var layerId in layerIdList)
        {
            await InvalidateStorageLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
            await InvalidateLayerAsync(normalizedServiceId, layerId, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(normalizedServiceId) && layerIdList.Length == 0)
        {
            responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerPattern());
            responsePatterns.Add(ResponseCacheUtilities.BuildOgcPattern());
            responsePatterns.Add(ResponseCacheUtilities.BuildODataPattern());
        }

        await Task.WhenAll(
            EvictTagsAsync(tags, cancellationToken),
            EvictResponseCacheAsync(responsePatterns, cancellationToken),
            EvictCatalogCacheAsync(normalizedServiceId, layerIdList, cancellationToken)).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(normalizedServiceId, layerIdList, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotifyPublicExportAccessChangeAsync(
        string? serviceId,
        IReadOnlyCollection<int>? layerIds,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var listener = scope.ServiceProvider.GetService<Honua.Core.Features.Infrastructure.Abstractions.IPublicExportAccessChangeListener>();
            if (listener is not null)
            {
                await listener.OnAdministrativeAccessChangeAsync(serviceId, layerIds, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPublicExportAccessChangeFailed(_logger, ex);
        }
    }

    private async Task EvictTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken)
    {
        InvalidateMetadataDocumentCache();
        if (_cacheStore == null)
        {
            return;
        }

        foreach (var tag in tags.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _cacheStore.EvictByTagAsync(tag, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogEvictTagFailed(_logger, tag, ex);
            }
        }
    }

    private void InvalidateMetadataDocumentCache() => _metadataDocumentCache?.Invalidate();

    private async Task EvictResponseCacheAsync(IEnumerable<string> patterns, CancellationToken cancellationToken)
    {
        if (_responseCache == null)
        {
            return;
        }

        foreach (var pattern in patterns.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            try
            {
                await _responseCache.RemoveByPatternAsync(pattern, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogEvictPatternFailed(_logger, pattern, ex);
            }
        }
    }

    private async Task EvictCatalogCacheAsync(
        string? serviceId,
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        if (_metadataCache == null)
        {
            return;
        }

        var keys = new List<string>
        {
            CatalogCacheKeys.ServiceListKey,
            CatalogCacheKeys.LayerListKey
        };

        if (!string.IsNullOrWhiteSpace(serviceId))
        {
            keys.Add($"{CatalogCacheKeys.ServiceKeyPrefix}{serviceId}");
            keys.Add($"{CatalogCacheKeys.ServiceExistsKeyPrefix}{serviceId}");
        }

        foreach (var layerId in layerIds)
        {
            keys.Add($"{CatalogCacheKeys.LayerKeyPrefix}{layerId}");
            keys.Add($"{CatalogCacheKeys.LayerExistsKeyPrefix}{layerId}");
        }

        string? currentSchema = SchemaContext.AmbientCurrentSchema;

        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string scopedKey = await CatalogCacheKeys.ScopeKeyAsync(
                _metadataCache,
                key,
                currentSchema,
                cancellationToken).ConfigureAwait(false);

            // Notify the refresh coordinator so any pending background refresh
            // for this key skips stale-value restoration on failure.
            _refreshCoordinator?.NotifyInvalidation(scopedKey);

            try
            {
                await _metadataCache.RemoveAsync(scopedKey, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogEvictMetadataKeyFailed(_logger, scopedKey, ex);
            }
        }

        // Metadata cache keys are already schema-scoped by the cache implementation for
        // the current request. Explicit scoped wildcard invalidation requires cache enumeration
        // on mutation paths, so this invalidator sticks to direct-key eviction here.
    }
    private async Task<string[]> ResolveLayerServiceIdsAsync(
        string? serviceId,
        int? layerId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(serviceId))
        {
            return [NormalizeServiceId(serviceId)];
        }

        if (!layerId.HasValue)
        {
            return [];
        }

        try
        {
            var snapshot = await ReadMetadataSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                return [];
            }
            var serviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matchedPublications = ResolvePublicationsForUnscopedLayerId(snapshot, layerId.Value);
            foreach (var pub in matchedPublications)
            {
                if (snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service))
                {
                    serviceIds.Add(NormalizeServiceId(service.Metadata.Name));
                }
            }
            return serviceIds.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogResolveLayerServicesFailed(_logger, layerId.Value, ex);
            return [];
        }
    }

    private async Task<string[]> ResolveLayerCollectionIdsAsync(
        string? serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        var collectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            layerId.ToString(CultureInfo.InvariantCulture)
        };

        try
        {
            var snapshot = await ReadMetadataSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                return collectionIds.ToArray();
            }

            var matchedPublications = string.IsNullOrWhiteSpace(serviceId)
                ? ResolvePublicationsForUnscopedLayerId(snapshot, layerId)
                : ResolvePublicationsForScopedLayer(snapshot, serviceId, layerId);

            foreach (var pub in matchedPublications)
            {
                var resource = snapshot.ResolveResource(pub);
                AddPublicationCollectionAliases(collectionIds, pub, resource);
                if (snapshot.ResolveStorageLayerId(pub, resource) is int storageLayerId)
                {
                    // STAC collections and OData layers advertise the storage layer id.
                    collectionIds.Add(storageLayerId.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogResolveLayerCollectionIdsFailed(_logger, layerId, ex);
        }

        return collectionIds.ToArray();
    }

    private static MetadataV2Layer[] ResolvePublicationsForUnscopedLayerId(
        MetadataV2GraphSnapshot snapshot,
        int layerId)
    {
        var byStorage = snapshot.PublicationsForStorageLayer(layerId).ToArray();
        if (byStorage.Length > 0)
        {
            return byStorage;
        }

        return snapshot.Graph.Publications
            .Where(publication => publication.LayerIndex == layerId && snapshot.IsRoutable(publication))
            .ToArray();
    }

    private static MetadataV2Layer[] ResolvePublicationsForScopedLayer(
        MetadataV2GraphSnapshot snapshot,
        string serviceId,
        int layerId)
    {
        var trimmed = serviceId.Trim();
        return snapshot.Graph.Publications
            .Where(publication =>
                publication.LayerIndex == layerId &&
                snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) &&
                (string.Equals(service.Metadata.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(service.Metadata.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(service.EffectivePublicName, trimmed, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private async Task<string[]> ResolveCollectionIdsAsync(
        string collectionId,
        CancellationToken cancellationToken)
    {
        var collectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            collectionId
        };

        try
        {
            var snapshot = await ReadMetadataSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                return collectionIds.ToArray();
            }
            MetadataV2Layer? matchedPub = null;
            MetadataV2Object? matchedResource = null;

            if (int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
            {
                var numericMatches = ResolvePublicationsForUnscopedLayerId(snapshot, layerId);
                if (numericMatches.Length > 0)
                {
                    foreach (var pub in numericMatches)
                    {
                        AddPublicationCollectionAliases(collectionIds, pub, snapshot.ResolveResource(pub));
                    }

                    return collectionIds.ToArray();
                }
            }

            // Not rewritten as .Where(...).FirstOrDefault(): the matched resource
            // and its publication must be assigned together from the same match,
            // which a single Where/FirstOrDefault projection can't express cleanly.
            foreach (var resource in (snapshot.Graph.Resources).Where(resource => string.Equals(resource.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase)))
            {
                matchedResource = resource;
                matchedPub = snapshot.Index.PublicationsByResource[resource.Metadata.Id].OrderBy(p => p.LayerIndex ?? int.MaxValue).FirstOrDefault();
                break;
            }

            if (matchedPub is not null)
            {
                AddPublicationCollectionAliases(collectionIds, matchedPub, matchedResource);
            }
            else if (matchedResource is not null)
            {
                AddResourceCollectionAliases(collectionIds, matchedResource);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogResolveCollectionIdsFailed(_logger, collectionId, ex);
        }

        return collectionIds.ToArray();
    }

    private static void AddPublicationCollectionAliases(
        HashSet<string> collectionIds,
        MetadataV2Layer publication,
        MetadataV2Object? resource)
    {
        if (!string.IsNullOrWhiteSpace(publication.Metadata.Id))
        {
            collectionIds.Add(publication.Metadata.Id);
        }

        var advertised = LayerValidationHelpers.AdvertisedCollectionId(publication, resource);
        if (!string.IsNullOrWhiteSpace(advertised))
        {
            collectionIds.Add(advertised);
        }

        if (!string.IsNullOrWhiteSpace(publication.ServiceLocalId))
        {
            collectionIds.Add(publication.ServiceLocalId);
        }

        if (!string.IsNullOrWhiteSpace(publication.Path))
        {
            collectionIds.Add(publication.Path);
        }

        if (publication.LayerIndex.HasValue)
        {
            collectionIds.Add(publication.LayerIndex.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (resource is not null)
        {
            AddResourceCollectionAliases(collectionIds, resource);
        }
    }

    private static void AddResourceCollectionAliases(HashSet<string> collectionIds, MetadataV2Object resource)
    {
        if (!string.IsNullOrWhiteSpace(resource.Metadata.Id))
        {
            collectionIds.Add(resource.Metadata.Id);
        }

        if (!string.IsNullOrWhiteSpace(resource.Metadata.Name))
        {
            collectionIds.Add(resource.Metadata.Name);
        }

        if (!string.IsNullOrWhiteSpace(resource.Metadata.Title))
        {
            collectionIds.Add(resource.Metadata.Title);
        }
    }

    private static string NormalizeServiceId(string serviceId)
        => serviceId.Trim().ToLowerInvariant();

    [LoggerMessage(EventId = 4510, Level = LogLevel.Warning,
        Message = "Failed to evict output cache tag {Tag}")]
    private static partial void LogEvictTagFailed(ILogger logger, string tag, Exception exception);

    [LoggerMessage(EventId = 4511, Level = LogLevel.Warning,
        Message = "Failed to evict response cache pattern {Pattern}")]
    private static partial void LogEvictPatternFailed(ILogger logger, string pattern, Exception exception);

    [LoggerMessage(EventId = 4512, Level = LogLevel.Warning,
        Message = "Failed to evict metadata cache key {Key}")]
    private static partial void LogEvictMetadataKeyFailed(ILogger logger, string key, Exception exception);

    [LoggerMessage(EventId = 4515, Level = LogLevel.Warning,
        Message = "Failed to resolve owning services for layer {LayerId} during cache invalidation")]
    private static partial void LogResolveLayerServicesFailed(ILogger logger, int layerId, Exception exception);

    [LoggerMessage(EventId = 4516, Level = LogLevel.Warning,
        Message = "Failed to resolve OGC collection identifiers for layer {LayerId} during cache invalidation")]
    private static partial void LogResolveLayerCollectionIdsFailed(ILogger logger, int layerId, Exception exception);

    [LoggerMessage(EventId = 4517, Level = LogLevel.Warning,
        Message = "Failed to resolve OGC collection identifiers for collection {CollectionId} during cache invalidation")]
    private static partial void LogResolveCollectionIdsFailed(ILogger logger, string collectionId, Exception exception);

    [LoggerMessage(EventId = 4519, Level = LogLevel.Warning,
        Message = "Failed to evaluate public export revocation after administrative access change")]
    private static partial void LogPublicExportAccessChangeFailed(ILogger logger, Exception exception);
}
