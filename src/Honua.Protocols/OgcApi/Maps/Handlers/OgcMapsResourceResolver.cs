// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Api.Maps.Handlers;

internal static class OgcMapsResourceResolver
{
    private const string OgcApiMapsProtocol = "OGC-API-Maps";
    // A snapshot is immutable and the graph provider already bounds its lifetime by metadata
    // cache invalidation/TTL. Keep only pure, per-resource transform results here; never cache
    // an authorization-dependent dataset extent or landing response.
    private static readonly ConditionalWeakTable<MetadataV2GraphSnapshot, ConcurrentDictionary<(string ResourceId, int TargetSrid), CachedTransform>>
        TransformCache = new();

    internal sealed record AuthorizedCollection(MetadataV2Object Resource, MetadataV2Service Service)
    {
        public MetadataV2ServiceLayerTriple? Source { get; init; }

        public ResolvedMapLayer ToMapLayer(int layerId) => new(layerId, Resource.Metadata.Id) { Source = Source };
    }

    internal sealed record DatasetMapEntry(int LayerId, MetadataV2Object Resource, MetadataV2Service? Service)
    {
        public MetadataV2ServiceLayerTriple? Source { get; init; }

        public ResolvedMapLayer ToMapLayer() => new(LayerId, Resource.Metadata.Id) { Source = Source };
    }

    internal static async Task<(AuthorizedCollection? Collection, IResult? Error)> ResolveAuthorizedCollectionAsync(
        MetadataV2GraphSnapshot snapshot,
        (RequestedMapCollection Collection, HttpContext? Context, ILogger Logger) request,
        CancellationToken cancellationToken)
    {
        var ((layerId, source), context, logger) = request;
        var tenantId = context is null ? null : TenantScopeHelpers.ResolveRequestTenantId(context);
        var (resource, service) = source is { } requested
            ? (requested.Resource, requested.Service)
            : ResolveMapsResource(snapshot, (layerId, logger), tenantId);
        if (resource is null)
        {
            OgcMapsLog.CollectionNotFound(logger, layerId);
        }
        if (resource is null || !IsProtocolEnabled(service, OgcApiMapsProtocol))
        {
            var error = context is null
                ? Results.NotFound()
                : StandardErrorHelpers.CreateNotFound(context, $"Collection {layerId} not found");
            return (null, error);
        }
        if (context is not null)
        {
            var error = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return (null, error);
            }
        }
        return await WithCallerVisibleFieldsAsync(
            context,
            new(resource, service!) { Source = source ?? ResolveRenderSource(snapshot, (layerId, resource, service), tenantId) },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(AuthorizedCollection? Collection, IResult? Error)> WithCallerVisibleFieldsAsync(
        HttpContext? context,
        AuthorizedCollection collection,
        CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return (collection, null);
        }

        var resource = await CallerVisibleSchema
            .HideMaskedFieldsUnlessRefusedAsync(context, collection.Resource, cancellationToken).ConfigureAwait(false);
        return resource is null
            ? (null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage))
            : (collection with { Resource = resource }, null);
    }

    // Layers of one dataset that show different rows are separate entries; layers that show the same rows are one.
    public static List<DatasetMapEntry> EnumerateDatasetEntries(
        MetadataV2GraphSnapshot snapshot,
        ILogger logger,
        string? tenantId = null)
    {
        var entries = new List<DatasetMapEntry>();
        var seenStorageLayerIds = new HashSet<int>();
        foreach (var binding in snapshot.Graph.StorageBindings)
        {
            if (binding.StorageLayerId is not int storageLayerId ||
                !seenStorageLayerIds.Add(storageLayerId))
            {
                continue;
            }

            var (resolvedResource, resolvedService) = ResolveMapsResource(snapshot, (storageLayerId, logger), tenantId);
            if (resolvedResource is not null)
            {
                var views = EnumerateRenderSources(snapshot, (storageLayerId, resolvedResource), tenantId)
                    .DistinctBy(source => LayerReadSecurityTarget.ViewOf(snapshot, resolvedResource, source.Publication))
                    .Select(source => new DatasetMapEntry(storageLayerId, resolvedResource, source.Service) { Source = source })
                    .ToArray();
                entries.AddRange(views.Length > 0
                    ? views
                    : [new DatasetMapEntry(storageLayerId, resolvedResource, resolvedService)]);
            }
            else if (FirstListedDataset(snapshot, storageLayerId) is { } indexResource &&
                     !snapshot.Index.PublicationsByResource[indexResource.Metadata.Id].Any())
            {
                entries.Add(new DatasetMapEntry(
                    storageLayerId, indexResource, ResolveOgcApiMapsService(snapshot, indexResource, tenantId)));
            }
        }

        return entries;
    }

    public static async Task<(FeatureExtent? Extent, bool TransformUnavailable)> BuildDatasetExtentAsync(
        IEnumerable<MetadataV2Object> resources,
        ICoordinateTransformService? coordinateTransformService,
        CancellationToken cancellationToken,
        MetadataV2GraphSnapshot? snapshot = null)
    {
        FeatureExtent? combined = null;
        foreach (var resource in resources)
        {
            var bbox = resource.ReadBbox();
            if (bbox is null)
            {
                continue;
            }

            var srid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
            var extent = FeatureExtent.Create(bbox.West, bbox.South, bbox.East, bbox.North, srid);

            if (combined is not { } current)
            {
                combined = extent;
                continue;
            }

            if (current.SpatialReference != extent.SpatialReference)
            {
                if (coordinateTransformService is null)
                {
                    return (null, true);
                }

                var transformed = snapshot is null
                    ? await TransformExtentAsync(extent, current.SpatialReference, coordinateTransformService, cancellationToken).ConfigureAwait(false)
                    : await TransformCachedExtentAsync(snapshot, resource, extent, current.SpatialReference,
                        coordinateTransformService, cancellationToken).ConfigureAwait(false);
                if (transformed is not { } bounds)
                {
                    return (null, true);
                }

                extent = bounds;
            }

            combined = FeatureExtent.Create(
                Math.Min(current.MinX, extent.MinX),
                Math.Min(current.MinY, extent.MinY),
                Math.Max(current.MaxX, extent.MaxX),
                Math.Max(current.MaxY, extent.MaxY),
                current.SpatialReference);
        }

        return (combined, false);
    }

    private static async Task<FeatureExtent?> TransformCachedExtentAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        FeatureExtent extent,
        int targetSrid,
        ICoordinateTransformService coordinateTransformService,
        CancellationToken cancellationToken)
    {
        var cache = TransformCache.GetValue(snapshot, static _ => new());
        var entry = cache.GetOrAdd((resource.Metadata.Id, targetSrid), static _ => new CachedTransform());
        if (entry.Result is { } cached)
        {
            return cached.Extent;
        }

        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (entry.Result is { } completed)
            {
                return completed.Extent;
            }

            var transformed = await TransformExtentAsync(extent, targetSrid, coordinateTransformService,
                cancellationToken).ConfigureAwait(false);
            if (transformed is not null)
            {
                entry.Result = new TransformResult(transformed.Value);
            }
            return transformed;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static async Task<FeatureExtent?> TransformExtentAsync(
        FeatureExtent extent,
        int targetSrid,
        ICoordinateTransformService coordinateTransformService,
        CancellationToken cancellationToken)
    {
        var transformed = await coordinateTransformService.TransformExtentAsync(
            extent.MinX, extent.MinY, extent.MaxX, extent.MaxY,
            extent.SpatialReference, targetSrid, cancellationToken).ConfigureAwait(false);
        return transformed is { } bounds
            ? FeatureExtent.Create(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, targetSrid)
            : null;
    }

    private sealed class CachedTransform
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public volatile TransformResult? Result;
    }

    private sealed record TransformResult(FeatureExtent Extent);

    public static (MetadataV2Object? Resource, MetadataV2Service? Service) ResolveMapsResource(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        ILogger logger)
        => ResolveMapsResource(snapshot, (storageLayerId, logger), tenantId: null);

    public static (MetadataV2Object? Resource, MetadataV2Service? Service) ResolveMapsResource(
        MetadataV2GraphSnapshot snapshot,
        (int StorageLayerId, ILogger Logger) request,
        string? tenantId)
    {
        var (storageLayerId, logger) = request;
        var indexedResource = FirstListedDataset(snapshot, storageLayerId);
        if (indexedResource is not null)
        {
            var indexedService = ResolveOgcApiMapsService(snapshot, indexedResource, tenantId);
            if (indexedService is not null)
            {
                return (indexedResource, indexedService);
            }
        }

        foreach (var binding in snapshot.Graph.StorageBindings)
        {
            if (binding.StorageLayerId != storageLayerId ||
                !snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
            {
                continue;
            }

            var service = ResolveOgcApiMapsService(snapshot, resource, tenantId);
            if (service is null)
            {
                continue;
            }

            if (indexedResource is not null &&
                !string.Equals(indexedResource.Metadata.Id, resource.Metadata.Id, StringComparison.Ordinal))
            {
                OgcMapsLog.StorageLayerCollisionFallback(
                    logger,
                    storageLayerId,
                    indexedResource.Metadata.Id,
                    resource.Metadata.Id);
            }

            return (resource, service);
        }

        return (null, null);
    }

    // A map draws a raster or features, so the number is not looked up by kind.
    private static MetadataV2Object? FirstListedDataset(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId == storageLayerId)
            .Select(binding => snapshot.Index.ResourcesById.GetValueOrDefault(binding.ResourceId))
            .FirstOrDefault(static resource => resource is not null);

    public static MetadataV2Service? ResolveOgcApiMapsService(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, string? tenantId = null)
        => EnumerateOgcApiMapsPublications(snapshot, resource, tenantId).Select(static source => source.Service).FirstOrDefault();

    // The authorized service's publication bound to the requested storage layer, so a layer published from a
    // customer's table is drawn from that table under the policy that admitted the request.
    public static MetadataV2ServiceLayerTriple? ResolveRenderSource(
        MetadataV2GraphSnapshot snapshot,
        (int StorageLayerId, MetadataV2Object Resource, MetadataV2Service? Service) layer,
        string? tenantId)
        => EnumerateRenderSources(snapshot, (layer.StorageLayerId, layer.Resource), tenantId)
            .Where(source => string.Equals(source.Service.Metadata.Id, layer.Service?.Metadata.Id, StringComparison.Ordinal))
            .Select(static source => (MetadataV2ServiceLayerTriple?)source)
            .FirstOrDefault();

    private static IEnumerable<MetadataV2ServiceLayerTriple> EnumerateRenderSources(
        MetadataV2GraphSnapshot snapshot,
        (int StorageLayerId, MetadataV2Object Resource) layer,
        string? tenantId)
        => EnumerateOgcApiMapsPublications(snapshot, layer.Resource, tenantId)
            .Where(source => snapshot.ResolveStorageLayerId(source.Publication, layer.Resource) == layer.StorageLayerId)
            .Select(source => source with { StorageLayerId = layer.StorageLayerId, Snapshot = snapshot });

    private static IEnumerable<MetadataV2ServiceLayerTriple> EnumerateOgcApiMapsPublications(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        string? tenantId)
    {
        foreach (var publication in TenantScopeHelpers.FilterVisiblePublications(
                     snapshot, snapshot.Index.PublicationsByResource[resource.Metadata.Id], tenantId))
        {
            if (snapshot.IsRoutable(publication) &&
                snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidate) &&
                ServiceProtocols.IsProtocolEnabled(candidate, publication, OgcApiMapsProtocol))
            {
                yield return new MetadataV2ServiceLayerTriple(candidate, publication, resource);
            }
        }
    }

    public static bool IsProtocolEnabled(MetadataV2Service? service, string protocol)
        => ServiceProtocols.IsProtocolEnabled(service, protocol);

    public static bool IsProtocolEnabled(MetadataV2Service? service, MetadataV2Layer? publication, string protocol)
        => ServiceProtocols.IsProtocolEnabled(service, publication, protocol);
}
