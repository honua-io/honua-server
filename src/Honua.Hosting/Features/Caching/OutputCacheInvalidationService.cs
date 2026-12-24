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

internal sealed partial class OutputCacheInvalidationService : IQueryResponseCacheInvalidator, IEditedLayerCacheInvalidator
{
    private readonly IOutputCacheStore? _cacheStore;
    private readonly IResponseCache? _responseCache;
    private readonly ICacheService? _metadataCache;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICacheRefreshCoordinator? _refreshCoordinator;
    private readonly ILogger<OutputCacheInvalidationService> _logger;
    private readonly CdnInvalidationService? _cdnInvalidation;
    private readonly MetadataDocumentByteCache? _metadataDocumentCache;
    private readonly Honua.Core.Features.Infrastructure.Monitoring.CatalogRevisionLagTracker? _revisionLagTracker;
    private readonly SharedCacheObservabilityTracker? _cacheObservability;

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
        _revisionLagTracker = scope.ServiceProvider.GetService<Honua.Core.Features.Infrastructure.Monitoring.CatalogRevisionLagTracker>();
        _cacheObservability = scope.ServiceProvider.GetService<SharedCacheObservabilityTracker>();
    }

    public async Task InvalidateStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        _revisionLagTracker?.RecordInvalidationInitiated();
        _cacheObservability?.RecordAccessChange();
        await EvictStorageLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(serviceId: null, [storageLayerId], cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        var snapshot = await ReadStorageInvalidationSnapshotAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            await EvictTagsAsync(LayerTags(storageLayerId), cancellationToken).ConfigureAwait(false);
            await EvictQueryResponsesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var tags = new List<string>(LayerTags(storageLayerId))
        {
            "ogc-metadata",
            "ogc-tiles",
            "ogc-maps",
            "mvt-tiles",
        };
        var responsePatterns = new List<string>
        {
            ResponseCacheUtilities.BuildODataLayerPattern(storageLayerId),
        };
        var collectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            storageLayerId.ToString(CultureInfo.InvariantCulture),
        };

        var publications = PublicationsEditedWithStorageLayer(snapshot, storageLayerId).ToArray();
        foreach (var publication in publications)
        {
            if (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
            {
                var normalizedServiceId = NormalizeServiceId(service.Metadata.Name);
                tags.Add($"service:{normalizedServiceId}");
                responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerServicePattern(normalizedServiceId));
                if (publication.LayerIndex.HasValue)
                {
                    responsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(
                        normalizedServiceId, publication.LayerIndex.Value));
                }
            }

            AddPublicationCollectionAliases(collectionIds, snapshot, publication, snapshot.ResolveResource(publication));
        }

        foreach (var collectionId in collectionIds)
        {
            tags.Add($"collection:{collectionId.Trim().ToLowerInvariant()}");
            responsePatterns.Add(ResponseCacheUtilities.BuildOgcCollectionPattern(collectionId));
        }

        await Task.WhenAll(
            EvictTagsAsync(tags, cancellationToken),
            EvictResponseCacheAsync(responsePatterns, cancellationToken)).ConfigureAwait(false);
    }

    // The in-process eviction and the CDN purge of a storage edit must reach the same publications, including those that name
    // their storage only through their resource or their layer index.
    private static IEnumerable<MetadataV2Layer> PublicationsEditedWithStorageLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => snapshot.Graph.Publications.Where(publication =>
            snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, snapshot.ResolveResource(publication)) == storageLayerId);

    private static readonly string[] SharedLayerTags =
    [
        "service-metadata",
        "stac-metadata",
        "tiles",
        "layer-metadata",
        "layer-styles",
        "terrain",
        "ogc-maps",
        "ogc-styles",
    ];

    private static string[] LayerTags(int layerId)
        => [$"layer:{layerId}", .. SharedLayerTags];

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
        var targets = new LayerEvictionTargets([], [], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var snapshot = serviceLayerIndex.HasValue
            ? await TryReadLayerSnapshotAsync(serviceLayerIndex.Value, cancellationToken).ConfigureAwait(false)
            : null;

        if (!string.IsNullOrWhiteSpace(serviceId))
        {
            CollectScopedLayerEvictions(serviceId, serviceLayerIndex, snapshot, targets);
        }
        else if (serviceLayerIndex.HasValue)
        {
            CollectUnscopedLayerEvictions(serviceLayerIndex.Value, snapshot, targets);
        }

        foreach (var ogcCollectionId in targets.CollectionIds)
        {
            targets.Tags.Add($"collection:{ogcCollectionId.Trim().ToLowerInvariant()}");
            targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildOgcCollectionPattern(ogcCollectionId));
        }

        targets.Tags.Add("ogc-metadata");
        targets.Tags.Add("ogc-tiles");
        targets.Tags.Add("ogc-maps");
        targets.Tags.Add("mvt-tiles");

        await Task.WhenAll(
            EvictTagsAsync(targets.Tags, cancellationToken),
            EvictResponseCacheAsync(targets.ResponsePatterns, cancellationToken)).ConfigureAwait(false);
    }

    private sealed record LayerEvictionTargets(
        List<string> Tags,
        List<string> ResponsePatterns,
        HashSet<string> CollectionIds);

    private async Task<MetadataV2GraphSnapshot?> TryReadLayerSnapshotAsync(int layerId, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadMetadataSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogResolveLayerCollectionIdsFailed(_logger, layerId, ex);
            return null;
        }
    }

    private static void CollectScopedLayerEvictions(
        string rawServiceId,
        int? serviceLayerIndex,
        MetadataV2GraphSnapshot? snapshot,
        LayerEvictionTargets targets)
    {
        var normalizedServiceId = NormalizeServiceId(rawServiceId);
        targets.Tags.Add($"service:{normalizedServiceId}");
        if (!serviceLayerIndex.HasValue)
        {
            return;
        }

        var layerIndex = serviceLayerIndex.Value;
        targets.Tags.AddRange(SharedLayerTags);
        targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerServicePattern(normalizedServiceId));
        targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(normalizedServiceId, layerIndex));

        if (snapshot is null)
        {
            targets.Tags.Add($"layer:{layerIndex}");
            targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(layerIndex));
            targets.CollectionIds.Add(layerIndex.ToString(CultureInfo.InvariantCulture));
            return;
        }

        var matchedPublications = ResolvePublicationsForScopedLayer(snapshot, rawServiceId, layerIndex);
        foreach (var pub in matchedPublications)
        {
            var resource = snapshot.ResolveResource(pub);
            AddPublicationCollectionAliases(targets.CollectionIds, snapshot, pub, resource);
            if (snapshot.ResolveStorageLayerId(pub, resource) is int storageLayerId)
            {
                targets.Tags.Add($"layer:{storageLayerId}");
                targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(storageLayerId));
                targets.CollectionIds.Add(storageLayerId.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private static void CollectUnscopedLayerEvictions(
        int layerId,
        MetadataV2GraphSnapshot? snapshot,
        LayerEvictionTargets targets)
    {
        targets.Tags.AddRange(LayerTags(layerId));
        targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(layerId));
        targets.CollectionIds.Add(layerId.ToString(CultureInfo.InvariantCulture));

        if (snapshot is null)
        {
            targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(layerId));
            return;
        }

        var matchedPublications = ResolvePublicationsForUnscopedLayerId(snapshot, layerId);
        if (matchedPublications.Length == 0)
        {
            targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(layerId));
            return;
        }

        foreach (var pub in matchedPublications)
        {
            if (snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service))
            {
                var normalizedServiceId = NormalizeServiceId(service.Metadata.Name);
                targets.Tags.Add($"service:{normalizedServiceId}");
                targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerServicePattern(normalizedServiceId));
                targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildFeatureServerLayerPattern(
                    normalizedServiceId, pub.LayerIndex ?? layerId));
            }

            var resource = snapshot.ResolveResource(pub);
            AddPublicationCollectionAliases(targets.CollectionIds, snapshot, pub, resource);
            if (snapshot.ResolveStorageLayerId(pub, resource) is int storageLayerId)
            {
                targets.CollectionIds.Add(storageLayerId.ToString(CultureInfo.InvariantCulture));
                if (storageLayerId != layerId)
                {
                    targets.Tags.Add($"layer:{storageLayerId}");
                    targets.ResponsePatterns.Add(ResponseCacheUtilities.BuildODataLayerPattern(storageLayerId));
                }
            }
        }
    }

    public async Task InvalidateCollectionAsync(string collectionId, CancellationToken cancellationToken)
    {
        await EvictCollectionAsync(collectionId, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictCollectionAsync(string collectionId, CancellationToken cancellationToken)
    {
        var collectionIds = await ResolveCollectionIdsAsync(collectionId, cancellationToken).ConfigureAwait(false);
        await EvictResolvedCollectionsAsync(collectionIds, cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictResolvedCollectionsAsync(
        IReadOnlyCollection<string> collectionIds,
        CancellationToken cancellationToken)
    {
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
        await EvictQueryResponsesAsync(cancellationToken).ConfigureAwait(false);
        await NotifyPublicExportAccessChangeAsync(serviceId: null, layerIds: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task EvictQueryResponsesAsync(CancellationToken cancellationToken)
    {
        InvalidateMetadataDocumentCache();
        await EvictResponseCacheAsync(
            [
                ResponseCacheUtilities.BuildFeatureServerPattern(),
                ResponseCacheUtilities.BuildOgcPattern(),
                ResponseCacheUtilities.BuildODataPattern(),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    public async Task InvalidateOgcMetadataAsync(CancellationToken cancellationToken)
    {
        await EvictOgcMetadataAsync(cancellationToken).ConfigureAwait(false);
        await InvalidateCdnForAdministrativeChangeAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task EvictOgcMetadataAsync(CancellationToken cancellationToken)
        => EvictTagsAsync(["ogc-metadata", "ogc-tiles", "ogc-maps"], cancellationToken);

    // The scene change is already saved, so its invalidation finishes even when the request has ended.
    // The caller still learns that its request ended.
    public async Task InvalidateSceneAsync(string? sceneId, CancellationToken requestAborted)
    {
        var tags = new List<string> { "scene" };
        if (!string.IsNullOrWhiteSpace(sceneId))
        {
            tags.Add($"scene:{sceneId.Trim().ToLowerInvariant()}");
        }

        await Task.WhenAll(
            EvictTagsAsync(tags, CancellationToken.None),
            InvalidateCdnForSceneAsync(sceneId, CancellationToken.None)).ConfigureAwait(false);
        requestAborted.ThrowIfCancellationRequested();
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
            .Where(publication =>
                publication.LayerIndex == layerId
                && snapshot.IsRoutable(publication)
                && snapshot.ResolveStorageLayerId(publication, snapshot.ResolveResource(publication)) is null)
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
                        AddPublicationCollectionAliases(collectionIds, snapshot, pub, snapshot.ResolveResource(pub));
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
                AddPublicationCollectionAliases(collectionIds, snapshot, matchedPub, matchedResource);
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
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object? resource)
    {
        var resolvedStorageLayerId = snapshot.ResolveStorageLayerId(publication, resource);
        var divergentLayerIndex = resolvedStorageLayerId.HasValue
            && publication.LayerIndex.HasValue
            && resolvedStorageLayerId.Value != publication.LayerIndex.Value
                ? publication.LayerIndex.Value.ToString(CultureInfo.InvariantCulture)
                : null;

        if (!string.IsNullOrWhiteSpace(publication.Metadata.Id))
        {
            collectionIds.Add(publication.Metadata.Id);
        }

        var advertised = LayerValidationHelpers.AdvertisedCollectionId(publication, resource);
        if (!string.IsNullOrWhiteSpace(advertised)
            && !string.Equals(advertised, divergentLayerIndex, StringComparison.Ordinal))
        {
            collectionIds.Add(advertised);
        }

        if (!string.IsNullOrWhiteSpace(publication.ServiceLocalId)
            && !string.Equals(publication.ServiceLocalId, divergentLayerIndex, StringComparison.Ordinal))
        {
            collectionIds.Add(publication.ServiceLocalId);
        }

        if (!string.IsNullOrWhiteSpace(publication.Path)
            && !string.Equals(publication.Path, divergentLayerIndex, StringComparison.Ordinal))
        {
            collectionIds.Add(publication.Path);
        }

        if (resolvedStorageLayerId.HasValue)
        {
            collectionIds.Add(resolvedStorageLayerId.Value.ToString(CultureInfo.InvariantCulture));
        }
        else if (publication.LayerIndex.HasValue)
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
