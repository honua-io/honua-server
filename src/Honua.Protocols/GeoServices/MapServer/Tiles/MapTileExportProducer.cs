// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.MapServer;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer.Tiles;

internal sealed class MapTileExportProducer(IServiceScopeFactory scopeFactory) : ITileExportPackageProducer
{
    public bool CanProduce(TileExportJobPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.SourceKind == TileExportSourceKind.Map && plan.Source is TileExportMapSourceDescriptor;
    }

    public async Task ProduceAsync(TileExportJobPlan plan, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);

        var descriptor = (TileExportMapSourceDescriptor)plan.Source;

        // A fresh DI scope owns the scoped metadata graph / feature readers for the whole streamed
        // enumeration, so the singleton executor never captures a request-lifetime dependency.
        await using var scope = scopeFactory.CreateAsyncScope();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();

        // Pin the exact revision the submission captured; the source fence has already verified it is
        // still available, so a null snapshot here is a genuine mid-flight loss and fails the job.
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Pinned metadata revision {descriptor.MetadataRevision} is no longer available for the tile export.");
        var serviceId = TileExportSourceResourceId.Resolve(plan);
        if (!snapshot.Index.ServicesById.TryGetValue(serviceId, out var service))
        {
            throw new InvalidOperationException(
                $"MapServer service '{serviceId}' is not present in the pinned metadata revision.");
        }

        // Resolve exactly the pinned layers to Web-Mercator render descriptors, mirroring the
        // synchronous exportTiles handler (HasMapServerGeometry filter + CreateRenderLayerDescriptorFromV2
        // over the storage layer id) so a queued export renders byte-identically to the sync path.
        var renderLayers = MapTileExportLayerResolver.BuildRenderLayers(snapshot, service, descriptor.Layers, out var serviceSrid);
        var maxFeatures = service.Settings?.MaxFeaturesPerLayer ?? MaxFeaturesPerLayer;

        await TileExportPackagePipeline.WriteAsync(
            plan,
            destination,
            RenderTilesAsync(scope.ServiceProvider, plan, serviceSrid, renderLayers, maxFeatures, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<TilePackageWriter.PackagedTile> RenderTilesAsync(
        IServiceProvider services,
        TileExportJobPlan plan,
        int serviceSrid,
        IReadOnlyList<RenderLayerDescriptor> renderLayers,
        int maxFeatures,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The grid planner yields coordinates in canonical bundle order without materializing the
        // full grid; every tile is rendered and packaged (matching the sync exportTiles handler,
        // which never skips a tile) so the package carries the full requested mosaic.
        var visibleLayersByZoom = new Dictionary<int, RenderLayerDescriptor[]>();
        foreach (var tile in TileExportGridPlanner.Create(plan).Tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visibleLayersByZoom.TryGetValue(tile.Level, out var visibleLayers))
            {
                visibleLayers = MapServerEndpoints.FilterRenderLayersForTileZoom(renderLayers, tile.Level);
                visibleLayersByZoom[tile.Level] = visibleLayers;
            }

            var bytes = await RenderRasterTileForExportAsync(
                services,
                serviceSrid,
                visibleLayers,
                tile.Level,
                tile.Row,
                tile.Column,
                maxFeatures,
                cancellationToken).ConfigureAwait(false);
            yield return new TilePackageWriter.PackagedTile(tile.Level, tile.Column, tile.Row, bytes);
        }
    }
}

// The queued map export confirms the pinned revision, service, and layers are still resolvable, so it does not render newer or missing state under the old artifact identity.
internal sealed class MapTileExportSourceFence(IServiceScopeFactory scopeFactory) : ITileExportSourceFence
{
    public TileExportSourceKind SourceKind => TileExportSourceKind.Map;

    public async ValueTask<bool> IsAvailableAsync(TileExportJobPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Source is not TileExportMapSourceDescriptor descriptor ||
            !TileExportMapPublicationPolicy.IsCurrent(descriptor))
        {
            return false;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false);
        return snapshot is not null
            && snapshot.Index.ServicesById.TryGetValue(TileExportSourceResourceId.Resolve(plan), out var service)
            && MapTileExportLayerResolver.AllPinnedLayersResolve(snapshot, service, descriptor.Layers);
    }

    public async ValueTask<bool> ReadsLiveSourceAsync(TileExportJobPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Source is not TileExportMapSourceDescriptor descriptor)
        {
            return false;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false);
        return snapshot is null
            || !snapshot.Index.ServicesById.TryGetValue(TileExportSourceResourceId.Resolve(plan), out var service)
            || MapTileExportLayerResolver.AnyPinnedLayerReadsSource(snapshot, service, descriptor.Layers);
    }
}

internal static class MapTileExportLayerResolver
{
    internal static RenderLayerDescriptor[] BuildRenderLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        ImmutableArray<TileExportMapLayerSelection> pinnedLayers,
        out int serviceSrid)
    {
        var resolved = new List<(int StorageLayerId, MetadataV2ServiceLayerTriple Source)>(pinnedLayers.Length);
        var publicationsByLayerId = ResolvePublicationsByLayerId(snapshot, service);
        foreach (var selection in pinnedLayers)
        {
            var publication = ResolvePublication(publicationsByLayerId, service, selection);
            var resource = snapshot.ResolveResource(publication)
                ?? throw new InvalidOperationException(
                    $"MapServer layer '{selection.LayerId}' has no resolvable resource in the pinned metadata revision.");

            // Non-geometry (table) layers never contribute pixels; the sync exportTiles path filters
            // them out before building render descriptors, so skip them here for byte parity.
            if (!HasMapServerGeometry(resource))
            {
                continue;
            }

            var source = PinnedLayerSource(snapshot, service, (publication, resource));
            resolved.Add((source.StorageLayerId ?? ParseLayerId(selection.LayerId), source));
        }

        serviceSrid = service.ResolveSrid(resolved.Select(static layer => layer.Source.Resource));

        return MapServerPaintOrder.BottomFirst(resolved
            .Select(static layer => CreateRenderLayerDescriptorFromV2(
                layer.StorageLayerId,
                true,
                layer.Source.Resource.ReadGeometryType()) with
            { Resource = layer.Source.Resource, Source = layer.Source })
            .ToArray());
    }

    // The public layer index stands in for the server's store only; a source read needs the binding's own storage layer id.
    private static MetadataV2ServiceLayerTriple PinnedLayerSource(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        (MetadataV2Layer Publication, MetadataV2Object Resource) layer)
        => new(service, layer.Publication, layer.Resource)
        {
            StorageLayerId = snapshot.ResolveStorageLayerId(layer.Publication) ?? snapshot.ResolveStorageLayerId(layer.Resource),
            Snapshot = snapshot
        };

    internal static bool AllPinnedLayersResolve(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        ImmutableArray<TileExportMapLayerSelection> pinnedLayers)
    {
        var publicationsByLayerId = ResolvePublicationsByLayerId(snapshot, service);
        foreach (var selection in pinnedLayers)
        {
            if (!int.TryParse(selection.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out var publicLayerId))
            {
                return false;
            }

            if (!publicationsByLayerId.TryGetValue(publicLayerId, out var publication) ||
                snapshot.ResolveResource(publication) is null)
            {
                return false;
            }
        }

        return true;
    }

    // A layer published from a customer's table changes with that table, not with the metadata revision.
    internal static bool AnyPinnedLayerReadsSource(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        ImmutableArray<TileExportMapLayerSelection> pinnedLayers)
    {
        var publicationsByLayerId = ResolvePublicationsByLayerId(snapshot, service);
        return pinnedLayers.Any(selection =>
            int.TryParse(selection.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out var publicLayerId)
            && publicationsByLayerId.TryGetValue(publicLayerId, out var publication)
            && snapshot.ResolveResource(publication) is { } resource
            && snapshot.ResolveStorageBinding(publication) is { } binding
            && !FeatureStorageMapping.IsServerManagedTable(resource, binding));
    }

    private static MetadataV2Layer ResolvePublication(
        Dictionary<int, MetadataV2Layer> publicationsByLayerId,
        MetadataV2Service service,
        TileExportMapLayerSelection selection)
    {
        var publicLayerId = ParseLayerId(selection.LayerId);
        return publicationsByLayerId.TryGetValue(publicLayerId, out var publication)
            ? publication
            : throw new InvalidOperationException(
                $"MapServer layer '{selection.LayerId}' is not published on service '{service.Metadata.Id}' in the pinned metadata revision.");
    }

    private static Dictionary<int, MetadataV2Layer> ResolvePublicationsByLayerId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service)
        => MapServerPublicationResolver.ResolveLayerPublications(
                snapshot, service, JobSecurityScope.Current?.Submitter?.TenantId)
            .ToDictionary(static publication => publication.LayerIndex!.Value);

    private static bool HasMapServerGeometry(MetadataV2Object resource)
        => resource.ReadGeometryType() != MetadataV2GeometryType.None
            || resource.FindPrimaryGeometryField() is not null;

    private static int ParseLayerId(string layerId)
        => int.TryParse(layerId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"MapServer tile-export layer id '{layerId}' is not a valid layer index.");
}
