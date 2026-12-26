// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// VectorTileServer vector tile data route. Implemented WITHOUT editing
// the shared VectorTileServerEndpoints.cs: the route is declared here in this partial file.
//
// The handler is a thin protocol adapter over the shared vector-tile pipeline. It resolves
// the GeoServices service by NAME (ValidateServiceV2Async, mirroring the foundation metadata
// handler), resolves each readable tiled publication -> storage layer id, then
// delegates to Honua.Infrastructure.Rendering.VectorTileExecution / ITileProvider.GetMvtTileAsync
// (the same canonical path FeatureServer's /tiles/{layerId}/{z}/{x}/{y}.mvt uses). No new
// data-access path is introduced.
//
// GSR addresses tiles as {z}/{y}/{x} over the WebMercatorQuad matrix set (top-left origin),
// which is the same origin as the canonical (x, y, z) tuple, so the mapping is direct
// (z -> zoomLevel, x -> tileCol, y -> tileRow).

using System.Diagnostics;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.VectorTileServer;

internal static partial class VectorTileServerEndpoints
{
    private const string VectorTileServerProtocolName = "VectorTileServer";
    private const string MvtContentType = "application/vnd.mapbox-vector-tile";

    private static void MapTileEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer/tile/{z:int}/{y:int}/{x:int}.pbf",
                static (HttpContext context, int z, int y, int x, CancellationToken cancellationToken)
                    => HandleGetTile(context, z, y, x, cancellationToken))
            .WithDisplayName("Get Vector Tile")
            .WithName("GetVectorTile")
            .WithSummary("Get an MVT vector tile (.pbf) from a VectorTileServer service")
            .WithDescription("Returns a protobuf-encoded MVT vector tile carrying one vector layer per readable layer of the service over the WebMercatorQuad tile matrix set.")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .CacheOutput("MvtTile")
            .WithSharedCacheClass(ResponseCacheClass.Tile)
            .Produces(200, contentType: MvtContentType)
            .Produces(204)
            .Produces(400)
            .Produces(404)
            .Produces(501);
    }

    private static async Task<IResult> HandleGetTile(HttpContext context, int z, int y, int x, CancellationToken cancellationToken)
    {
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var tileOptions = context.RequestServices.GetRequiredService<IOptions<TileOptions>>().Value;
        var tileLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;

        // Out-of-range zoom (LimitsOptions.Tiles) and bad coordinates -> 400, before any
        // metadata/data resolution, mirroring FeatureServer's HandleLayerTile.
        if (z < tileLimits.MinTileZoom || z > tileLimits.MaxTileZoom)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Zoom level {z} is outside supported range",
                [$"Supported zoom range is {tileLimits.MinTileZoom}-{tileLimits.MaxTileZoom}"]);
        }

        if (!TileMath.ValidateTileCoordinates(x, y, z))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Invalid tile coordinates: x={x}, y={y}, z={z}");
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "tile",
            HonuaTelemetry.Protocols.VectorTileServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "get-tile");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var resolved = await ResolveServicePrimaryAsync(context, serviceId, cancellationToken).ConfigureAwait(false);
            if (resolved.Primary is not { } primary)
            {
                return resolved.Error ?? StandardErrorHelpers.CreateNotFound(context,
                    $"Service '{resolved.Service!.EffectivePublicName}' has no tiled layer to render.");
            }

            var (service, snapshot) = (resolved.Service!, resolved.Snapshot!);
            if (resolved.Selection.Layers.Count > 1)
            {
                var composedResult = await ExecuteComposedTileAsync(
                    context, new ComposedTileTarget(resolved, serviceId, (x, y, z)), cancellationToken).ConfigureAwait(false);
                scope.SetSuccess(resolved.Selection.Layers.Count);
                scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);
                return composedResult;
            }

            var (publication, resource) = primary;
            SharedCacheResponse.UsePublication(context, service, publication);
            Honua.Infrastructure.Observability.LayerUsageContext.RecordPublication(context, service, publication);

            var storageLayerId = ResolveStorageLayerId(snapshot, primary);
            if (storageLayerId is null)
            {
                return StandardErrorHelpers.CreateNotFound(context,
                    $"Layer '{resource.Metadata.Name}' is not bound to a storage layer.");
            }

            var query = VectorTileExecution.CreateQuery(
                resource.ReadSrid() ?? SpatialReference.WGS84.Wkid);

            var fallbackProvider = context.RequestServices.GetRequiredService<ITileProvider>();
            var providerResolution = await new TileFeatureProviderResolver(
                context.RequestServices.GetService<FeatureProviderQueryRouter>()).ResolveTileProviderAsync(
                    new MetadataV2ServiceLayerTriple(service, publication, resource) { Snapshot = snapshot, StorageLayerId = storageLayerId.Value },
                    fallbackProvider,
                    cancellationToken).ConfigureAwait(false);
            if (providerResolution.Provider is null)
            {
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    $"Layer '{resource.Metadata.Name}' is backed by data provider '{providerResolution.UnsupportedProviderName}', " +
                    "which does not support vector tile generation.");
            }

            await TileGeneration.MarkWhenCurrentAsync(
                context, new TileGenerationTarget(snapshot, publication, storageLayerId.Value), cancellationToken).ConfigureAwait(false);

            // GSR tile/{z}/{y}/{x} -> canonical (tileCol=x, tileRow=y, zoom=z); same top-left origin.
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            var result = await VectorTileExecution.ExecuteAsync(
                context,
                providerResolution.Provider,
                storageLayerId.Value,
                x,
                y,
                z,
                await VectorTileQuery.ForLayerAsync(
                    context, TileLayerSource.For(snapshot, publication, resource), query).ConfigureAwait(false),
                tileOptions,
                tileLimits,
                cancellationToken,
                serviceId: serviceId,
                layerId: (publication.LayerIndex ?? storageLayerId.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));

            stopwatch.Stop();
            scope.SetSuccess();
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            scope.RecordException(ex);
            throw;
        }
    }

    private sealed record ComposedTileTarget(ServicePrimary Resolved, string ServiceId, (int X, int Y, int Z) Tile);

    private static async Task<IResult> ExecuteComposedTileAsync(
        HttpContext context, ComposedTileTarget target, CancellationToken cancellationToken)
    {
        var composed = await ResolveComposedLayersAsync(context, target.Resolved, cancellationToken).ConfigureAwait(false);
        if (composed.Count == 0)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Service '{target.Resolved.Service!.EffectivePublicName}' has no tiled layer to render.");
        }

        var request = new ComposedTileRequest
        {
            Layers = composed,
            TileCol = target.Tile.X,
            TileRow = target.Tile.Y,
            ZoomLevel = target.Tile.Z,
            TileOptions = context.RequestServices.GetRequiredService<IOptions<TileOptions>>().Value,
            TileLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles,
            ServiceId = target.ServiceId,
        };
        return await VectorTileExecution.ExecuteComposedAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    // A layer with no storage binding or no vector-tile-capable provider is left out of the tile rather than failing
    // the layers that can render.
    private static async Task<IReadOnlyList<ComposedTileLayer>> ResolveComposedLayersAsync(
        HttpContext context, ServicePrimary resolved, CancellationToken cancellationToken)
    {
        var (service, snapshot, layers) = (resolved.Service!, resolved.Snapshot!, resolved.Selection.Layers);
        var fallbackProvider = context.RequestServices.GetRequiredService<ITileProvider>();
        var resolver = new TileFeatureProviderResolver(context.RequestServices.GetService<FeatureProviderQueryRouter>());
        var composed = new List<ComposedTileLayer>(layers.Count);
        foreach (var layer in layers)
        {
            if (ResolveStorageLayerId(snapshot, layer.Descriptor) is not int storageLayerId)
            {
                continue;
            }

            var providerResolution = await resolver.ResolveTileProviderAsync(
                new MetadataV2ServiceLayerTriple(service, layer.Descriptor.Publication, layer.Resource) { Snapshot = snapshot, StorageLayerId = storageLayerId },
                fallbackProvider,
                cancellationToken)
                .ConfigureAwait(false);
            if (providerResolution.Provider is not { } provider)
            {
                continue;
            }

            var query = VectorTileExecution.CreateQuery(layer.Resource.ReadSrid() ?? SpatialReference.WGS84.Wkid);
            composed.Add(new ComposedTileLayer
            {
                Name = layer.SourceLayer,
                Provider = provider,
                StorageLayerId = storageLayerId,
                Query = await VectorTileQuery.ForLayerAsync(
                    context, TileLayerSource.For(snapshot, layer.Descriptor.Publication, layer.Resource), query).ConfigureAwait(false),
                Publication = layer.Descriptor.Publication,
            });
        }

        return composed;
    }
}
