// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Infrastructure.Caching;

internal sealed partial class OutputCacheInvalidationService
{
    // Data edits arrive here once per write; the CDN is told at most once per coalescing window.
    public async Task InvalidateEditedLayerAsync(string? serviceId, int layerId, CancellationToken cancellationToken)
    {
        try
        {
            await EvictLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
            if (_cdnInvalidation is not null)
            {
                var paths = await CdnPathsForEditedLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
                await InvalidateCdnAfterEditAsync(paths, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The edit is committed. Finish origin eviction before the CDN can refill from it, independently of the request.
            await EvictLayerAsync(serviceId, layerId, CancellationToken.None).ConfigureAwait(false);
            if (_cdnInvalidation is not null)
            {
                var paths = await CdnPathsForEditedLayerAsync(serviceId, layerId, CancellationToken.None).ConfigureAwait(false);
                _cdnInvalidation.InvalidateWithNextWindow(paths);
            }
            throw;
        }
    }

    public async Task InvalidateEditedStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        try
        {
            await EvictStorageLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
            var paths = await CdnPathsForEditedStorageLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
            await InvalidateCdnAfterEditAsync(paths, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await EvictStorageLayerAsync(storageLayerId, CancellationToken.None).ConfigureAwait(false);
            if (_cdnInvalidation is not null)
            {
                var paths = await CdnPathsForEditedStorageLayerAsync(storageLayerId, CancellationToken.None).ConfigureAwait(false);
                _cdnInvalidation.InvalidateWithNextWindow(paths);
            }
            throw;
        }
    }

    public async Task InvalidateEditedServiceCatalogAsync(
        string? serviceId,
        IEnumerable<int>? layerIds,
        CancellationToken cancellationToken)
    {
        var normalizedServiceId = string.IsNullOrWhiteSpace(serviceId)
            ? null
            : serviceId.Trim().ToLowerInvariant();
        int[] layerIdList = [.. layerIds?.Distinct() ?? []];
        try
        {
            await EvictServiceCatalogAsync(normalizedServiceId, layerIdList, cancellationToken).ConfigureAwait(false);
            if (_cdnInvalidation is not null)
            {
                var paths = await CdnPathsForEditedExtentAsync(serviceId, layerIdList, cancellationToken).ConfigureAwait(false);
                await InvalidateCdnAfterEditAsync(paths, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await EvictServiceCatalogAsync(normalizedServiceId, layerIdList, CancellationToken.None).ConfigureAwait(false);
            if (_cdnInvalidation is not null)
            {
                var paths = await CdnPathsForEditedExtentAsync(serviceId, layerIdList, CancellationToken.None).ConfigureAwait(false);
                _cdnInvalidation.InvalidateWithNextWindow(paths);
            }
            throw;
        }
    }

    public async Task InvalidateEditedCollectionAsync(string collectionId, CancellationToken cancellationToken)
    {
        await EvictCollectionAsync(collectionId, cancellationToken).ConfigureAwait(false);
        await InvalidateCdnAfterEditAsync(CdnPathsForEditedOgcSurface(), cancellationToken).ConfigureAwait(false);
    }

    public async Task InvalidateEditedOgcMetadataAsync(CancellationToken cancellationToken)
    {
        await EvictOgcMetadataAsync(cancellationToken).ConfigureAwait(false);
        await InvalidateCdnAfterEditAsync(CdnPathsForEditedOgcSurface(), cancellationToken).ConfigureAwait(false);
    }

    private string[] CdnPathsForEditedOgcSurface()
        => _cdnInvalidation is { TagsEnabled: true }
            ? CdnCacheTags.InvalidationsForOgcSurface
            : CdnPaths.EveryOgcSurface;

    private async Task<string[]> CdnPathsForEditedStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        if (_cdnInvalidation is not { TagsEnabled: true })
        {
            return CdnPaths.Everything;
        }

        var snapshot = await ReadStorageInvalidationSnapshotAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return CdnPaths.Everything;
        }

        var serviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var publication in PublicationsEditedWithStorageLayer(snapshot, storageLayerId))
        {
            if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
            {
                return CdnPaths.Everything;
            }

            serviceNames.Add(service.Metadata.Name);
            serviceNames.Add(service.EffectivePublicName);
        }

        return CdnCacheTags.InvalidationsForEditedLayer(TileNumbersOfStorageLayer(snapshot, storageLayerId), serviceNames);
    }

    private Task InvalidateCdnAfterEditAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
        => _cdnInvalidation?.InvalidateAfterEditAsync(paths, cancellationToken) ?? Task.CompletedTask;

    // Routes match without regard to case and the CDN keys with regard to it, so a path prefix cannot reach every cached
    // spelling of an address. A change that may reduce access therefore invalidates everything; it is rare, and lifetimes are short.
    private Task InvalidateCdnForAdministrativeChangeAsync(CancellationToken cancellationToken)
        => _cdnInvalidation?.InvalidateNowAsync(CdnPaths.Everything, cancellationToken) ?? Task.CompletedTask;

    // A tag reaches every cached spelling of an address, so it is also safe for a change that reduces access.
    private Task InvalidateCdnForSceneAsync(string? sceneId, CancellationToken cancellationToken)
        => _cdnInvalidation is { TagsEnabled: true } && !string.IsNullOrWhiteSpace(sceneId)
            ? _cdnInvalidation.InvalidateNowAsync(CdnCacheTags.InvalidationsForScene(sceneId), cancellationToken)
            : InvalidateCdnForAdministrativeChangeAsync(cancellationToken);

    private async Task<string[]> CdnPathsForEditedLayerAsync(string? serviceId, int layerId, CancellationToken cancellationToken)
    {
        var (catalogServices, servicePaths, storageLayerIds) = await ResolveCatalogEditTargetsAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        var tileLayerIds = ResolveEditedTileLayerIds(serviceId, layerId, storageLayerIds);
        if (_cdnInvalidation is { TagsEnabled: true })
        {
            var serviceNames = CombineServiceNames(serviceId, catalogServices);
            var tagInvalidations = new HashSet<string>(CdnCacheTags.InvalidationsForEditedLayer(tileLayerIds, serviceNames), StringComparer.Ordinal);
            if (tagInvalidations.Count > 0)
            {
                return [.. tagInvalidations];
            }
        }

        var resolvedServiceIds = await ResolveLayerServiceIdsAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        var targetServices = string.IsNullOrWhiteSpace(serviceId)
            ? resolvedServiceIds
            : [.. resolvedServiceIds, serviceId.Trim()];
        var pathInvalidations = new HashSet<string>(
            CdnPaths.ForEditedLayer(tileLayerIds[0], targetServices),
            StringComparer.Ordinal);
        pathInvalidations.UnionWith(CdnPaths.ForServicePaths(servicePaths));
        foreach (var storageLayerId in tileLayerIds.Skip(1))
        {
            pathInvalidations.Add($"/tiles/{storageLayerId}/*");
        }

        return [.. pathInvalidations];
    }

    private static int[] ResolveEditedTileLayerIds(string? serviceId, int layerId, int[] storageLayerIds)
    {
        if (storageLayerIds.Length == 0)
        {
            return [layerId];
        }

        return string.IsNullOrWhiteSpace(serviceId)
            ? [.. storageLayerIds.Append(layerId).Distinct()]
            : storageLayerIds;
    }

    private async Task<string[]> CdnPathsForEditedExtentAsync(
        string? serviceId,
        int[] storageLayerIds,
        CancellationToken cancellationToken)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layerId in storageLayerIds)
        {
            await AddEditedExtentLayerTargetsAsync(items, (serviceId, layerId), cancellationToken).ConfigureAwait(false);
        }

        if (items.Count == 0 && !string.IsNullOrWhiteSpace(serviceId))
        {
            var trimmed = serviceId.Trim();
            if (_cdnInvalidation is { TagsEnabled: true })
            {
                items.UnionWith(CdnCacheTags.InvalidationsForEditedLayer(0, [trimmed]));
            }
            else
            {
                items.UnionWith(CdnPaths.EveryOgcSurface);
                items.Add(CdnPaths.EveryStacSurface);
                items.UnionWith(CdnPaths.ForServicePaths([$"/rest/services/{Uri.EscapeDataString(trimmed)}"]));
            }
        }

        return items.Count > 0 ? [.. items] : CdnPaths.EveryOgcSurface;
    }

    private async Task AddEditedExtentLayerTargetsAsync(
        HashSet<string> items,
        (string? ServiceId, int StorageLayerId) target,
        CancellationToken cancellationToken)
    {
        var (catalogServices, servicePaths, resolvedStorageLayerIds) =
            await ResolveCatalogEditTargetsAsync(serviceId: null, target.StorageLayerId, cancellationToken).ConfigureAwait(false);
        var serviceNames = CombineServiceNames(target.ServiceId, catalogServices);
        if (_cdnInvalidation is { TagsEnabled: true })
        {
            items.UnionWith(CdnCacheTags.InvalidationsForEditedLayer(target.StorageLayerId, serviceNames));
            foreach (var resolvedStorageLayerId in resolvedStorageLayerIds.Where(id => id != target.StorageLayerId))
            {
                items.UnionWith(CdnCacheTags.InvalidationsForEditedStorageLayer(resolvedStorageLayerId));
            }
            return;
        }

        items.UnionWith(CdnPaths.ForEditedLayer(target.StorageLayerId, serviceNames));
        items.UnionWith(CdnPaths.ForServicePaths(servicePaths));
        foreach (var resolvedStorageLayerId in resolvedStorageLayerIds.Where(id => id != target.StorageLayerId))
        {
            items.Add($"/tiles/{resolvedStorageLayerId}/*");
        }
    }

    private static string[] CombineServiceNames(string? serviceId, string[] catalogServices)
    {
        var names = new HashSet<string>(catalogServices, StringComparer.OrdinalIgnoreCase);
        var editedService = serviceId?.Trim();
        if (!string.IsNullOrEmpty(editedService))
        {
            names.Add(editedService);
        }

        return [.. names];
    }

    // A response is tagged with the name its service is published under, its path is the folder and public name clients are handed, and storage-keyed tiles use the resolved storage layer id.
    private async Task<(string[] ServiceNames, string[] ServicePaths, int[] StorageLayerIds)> ResolveCatalogEditTargetsAsync(
        string? serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
            {
                return ([], [], []);
            }

            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            return ResolveEditTargetsFromSnapshot(snapshot, serviceId?.Trim(), layerId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogResolveLayerServicesFailed(_logger, layerId, ex);
            return ([], [], []);
        }
    }

    private static (string[] ServiceNames, string[] ServicePaths, int[] StorageLayerIds) ResolveEditTargetsFromSnapshot(
        MetadataV2GraphSnapshot snapshot,
        string? editedService,
        int layerId)
    {
        var publications = string.IsNullOrEmpty(editedService)
            ? ResolvePublicationsForUnscopedLayerId(snapshot, layerId)
            : ResolvePublicationsForScopedLayer(snapshot, editedService, layerId);

        var services = publications
            .Select(publication => snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId))
            .OfType<MetadataV2Service>()
            .ToArray();
        var serviceNames = services
            .SelectMany(static service => new[] { service.Metadata.Name, service.EffectivePublicName })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var storageLayerIds = publications
            .Select(publication => snapshot.ResolveStorageLayerId(publication, snapshot.ResolveResource(publication)))
            .OfType<int>()
            .Distinct()
            .SelectMany(storageLayerId => TileNumbersOfStorageLayer(snapshot, storageLayerId))
            .Distinct()
            .ToArray();
        var servicePaths = services
            .SelectMany(service => MetadataV2ServicePaths.GeoServicesPaths(snapshot.Graph, service))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return (serviceNames, servicePaths, storageLayerIds);
    }

    // Every layer published from the edited rows has tiles to refresh, each at the number its TileJSON gives.
    private static int[] TileNumbersOfStorageLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => [.. PublicationsEditedWithStorageLayer(snapshot, storageLayerId)
            .Select(publication => SharedLayerName.PublicNumber(snapshot, publication, publication.LayerIndex ?? storageLayerId))
            .Prepend(storageLayerId)
            .Distinct()];
}
