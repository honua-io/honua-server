// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;

using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;

namespace Honua.Server.Features.Admin.TileOperations;

internal sealed partial class TileOperationExecutionCore
{
    // Resource is the layer state the provider was resolved from, so the archive's hidden-field mask and
    // recorded read scope describe the same layer the provider reads.
    private sealed record TileSource(ITileProvider Provider, int StorageLayerId)
    {
        public MetadataV2Object? Resource { get; init; }

        public string? StorageBindingId { get; init; }

        // The layer the shared tile cache is drawn for.
        public MetadataV2Layer? Publication { get; init; }

        // The layer an archive of this source is made of.
        public MetadataV2Layer? AddressedPublication { get; init; }

        // A filtered layer is never served cached tiles, so tiles drawn for one are not stored.
        public bool TilesAreCacheable { get; init; } = true;
    }

    // The tile cache holds one tile for every unfiltered published layer of a storage binding, so it is drawn for one of those.
    private static MetadataV2Layer FindCachedPublication(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        MetadataV2Layer target)
    {
        var bindingId = snapshot.ResolveStorageBinding(target)?.Metadata.Id;
        return snapshot.Index.PublicationsByResource[target.ResourceId].FirstOrDefault(candidate =>
            !LayerReadSecurityTarget.ForLayer(snapshot, resource, candidate).HasPermanentFilter &&
            snapshot.IsRoutable(candidate) &&
            snapshot.ResolveStorageBinding(candidate)?.Metadata.Id == bindingId) ?? target;
    }

    private static async Task<IReadOnlyDictionary<int, TileSource>> ResolveTileSourcesAsync(
        TileOperationStartRequest request,
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var layerIds = await TileCacheTargetResolver.ResolveLayerIdsAsync(request, graphProvider, cancellationToken).ConfigureAwait(false);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var fallback = services.GetRequiredService<ITileProvider>();
        var resolver = new TileFeatureProviderResolver(services.GetService<FeatureProviderQueryRouter>());
        var service = string.IsNullOrWhiteSpace(request.ServiceId) ? null : snapshot.FindService(request.ServiceId);
        var sources = new Dictionary<int, TileSource>();
        foreach (var layerId in layerIds)
        {
            // Job IDs are service-local cache targets, not physical storage handles. Resolve
            // each independently so service-wide seed/warm jobs may span several connections.
            var candidates = service is null
                ? snapshot.Index.PublicationsById.Values
                    .Where(publication => snapshot.ResolveStorageLayerId(publication) == layerId).ToArray()
                : PMTilesProxySourceResolver.FindServiceLayer(snapshot, service.Metadata.Id, layerId) is { } addressed
                    ? new[] { addressed }
                    : Array.Empty<MetadataV2Layer>();
            if (candidates.Length == 0)
            {
                if (service is not null ||
                    (snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(layerId, out var binding) &&
                     !string.IsNullOrWhiteSpace(binding.ConnectionId)))
                {
                    throw new TileOperationTargetException("The tile operation target is not routable.");
                }

                sources.Add(layerId, new TileSource(fallback, layerId));
                continue;
            }

            // A bare numeric layer ID can collide across services. Never choose a foreign
            // binding by enumeration order; the caller must disambiguate with serviceId.
            var bindings = candidates.Select(publication => (
                    publication.ResourceId,
                    BindingId: snapshot.ResolveStorageBinding(publication)?.Metadata.Id))
                .Distinct().Count();
            if (bindings != 1)
            {
                throw new TileOperationTargetException("The tile operation layer is ambiguous; specify a serviceId with an unambiguous layer binding.");
            }

            var publication = Array.Find(candidates, snapshot.IsRoutable) ?? candidates[0];
            if (!snapshot.IsRoutable(publication))
            {
                throw new TileOperationTargetException("The tile operation target is not routable.");
            }

            var resource = snapshot.ResolveResource(publication)!;
            var owningService = snapshot.Index.ServicesById[publication.ServiceId];
            var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? layerId;
            var resolution = await resolver.ResolveTileProviderAsync(
                new MetadataV2ServiceLayerTriple(owningService, publication, resource) { Snapshot = snapshot, StorageLayerId = storageLayerId },
                namedLayer: candidates.Length == 1 ? publication : null,
                fallback,
                cancellationToken).ConfigureAwait(false);
            if (resolution.Provider is null)
            {
                throw new TileOperationTargetException("The configured data provider does not support vector tile generation for this layer.");
            }

            var cachedPublication = FindCachedPublication(snapshot, resource, publication);
            sources.Add(layerId, new TileSource(resolution.Provider, storageLayerId)
            {
                Resource = resource,
                StorageBindingId = snapshot.ResolveStorageBinding(publication)?.Metadata.Id,
                Publication = cachedPublication,
                TilesAreCacheable = !LayerReadSecurityTarget.ForLayer(snapshot, resource, cachedPublication).HasPermanentFilter,
                AddressedPublication = service is null
                    ? LayerReadSecurityTarget.FindUnambiguousLayer(snapshot, resource)
                    : publication,
            });
        }

        return sources;
    }

    private static string DescribeMissingTileTarget(
        MetadataV2GraphSnapshot snapshot,
        TileOperationStartRequest request,
        int layerId)
    {
        if (string.IsNullOrWhiteSpace(request.ServiceId))
        {
            return string.Create(CultureInfo.InvariantCulture, $"Layer {layerId} was not found for tile operation.");
        }

        var service = snapshot.FindService(request.ServiceId);
        if (service is null)
        {
            return $"Service '{request.ServiceId}' was not found.";
        }

        var byStorageId = snapshot.PublicationsForService(service.Metadata.Id)
            .FirstOrDefault(publication =>
                snapshot.ResolveStorageLayerId(publication) == layerId && publication.LayerIndex.HasValue);
        if (byStorageId is not null)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Layer {layerId} is a storage layer id, not a layer index in service '{request.ServiceId}'. "
                + $"Use layerId {byStorageId.LayerIndex!.Value} with serviceId '{request.ServiceId}', or omit serviceId to address by storage layer id.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Layer {layerId} was not found in service '{request.ServiceId}'.");
    }
}
