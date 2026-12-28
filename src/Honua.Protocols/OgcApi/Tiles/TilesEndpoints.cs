// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using SkiaSharp;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Api.Tiles;

internal static partial class TilesEndpoints
{
    private const string OgcApiTilesProtocol = MetadataV2ServiceProtocols.OgcApiTiles;
    private const int MaxCollectionsPerDatasetRasterTileRequest = 16;

    public static IEndpointRouteBuilder MapTilesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        MapDatasetTileEndpoints(endpoints);
        MapCollectionTileEndpoints(endpoints);
        return endpoints;
    }

    private static void MapDatasetTileEndpoints(IEndpointRouteBuilder endpoints)
    {
        MapTilesetMetadataResponses(endpoints.MapGet("/ogc/tiles/tiles", HandleGetDatasetTilesets)
            .WithDisplayName("OGC API Tiles Tilesets List")
            .WithName("OgcTilesTilesets")
            .WithSummary("Get available tilesets for the dataset")
            .WithDescription("Lists available tilesets for the dataset")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesTilesets")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<TileSetsList>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html));

        MapTilesetMetadataResponses(endpoints.MapGet("/ogc/tiles/tiles/{tileMatrixSetId}", HandleGetDatasetTileset)
            .WithDisplayName("OGC API Tiles Dataset Tileset")
            .WithName("OgcTilesDatasetTileset")
            .WithSummary("Get tileset metadata for the dataset")
            .WithDescription("Returns tileset metadata for the dataset and tile matrix set")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesDatasetTileset")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<TileSet>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html));

        MapTileByteResponses(endpoints.MapGet("/ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}", HandleGetDatasetTileItem)
            .WithDisplayName("OGC API Tiles Dataset Tile")
            .WithName("OgcTilesDatasetTile")
            .WithSummary("Get a tile for the dataset")
            .WithDescription("Returns an MVT vector tile or PNG tile for the dataset and tile coordinates")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesDatasetTile")
            .WithSharedCacheClass(ResponseCacheClass.Tile));
    }

    private static void MapCollectionTileEndpoints(IEndpointRouteBuilder endpoints)
    {
        MapTilesetMetadataResponses(endpoints.MapGet("/ogc/tiles/collections/{collectionId}/tiles", HandleGetCollectionTilesets)
            .WithDisplayName("OGC API Tiles Collection Tilesets List")
            .WithName("OgcTilesCollectionTilesets")
            .WithSummary("Get available tilesets for a collection")
            .WithDescription("Lists available tilesets for the specified collection")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesCollectionTilesets")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<TileSetsList>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html));

        MapTilesetMetadataResponses(endpoints.MapGet("/ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}", HandleGetCollectionTileset)
            .WithDisplayName("OGC API Tiles Collection Tileset")
            .WithName("OgcTilesCollectionTileset")
            .WithSummary("Get tileset metadata for a collection")
            .WithDescription("Returns tileset metadata for the specified collection and tile matrix set")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesCollectionTileset")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<TileSet>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html));

        MapTileByteResponses(endpoints.MapGet("/ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}", HandleGetCollectionTile)
            .WithDisplayName("OGC API Tiles Collection Tile")
            .WithName("OgcTilesCollectionTile")
            .WithSummary("Get a tile for a collection")
            .WithDescription("Returns an MVT vector tile or PNG tile for the specified collection and tile coordinates")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesTile")
            .WithSharedCacheClass(ResponseCacheClass.Tile));
    }

    private static void MapTilesetMetadataResponses(RouteHandlerBuilder builder) =>
        builder
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(406);

    private static void MapTileByteResponses(RouteHandlerBuilder builder) =>
        builder
            .Produces(200, contentType: MediaTypes.Mvt)
            .Produces(200, contentType: MediaTypes.Png)
            .Produces(204)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(406);

    private static async Task<IResult> HandleGetDatasetTilesets(
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var collections = OgcCommonUtilities.GetQueryValue(request, "collections");
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.DatasetTilesetMetadata);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out _))
        {
            return CreateFormatError(context, f);
        }

        var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
        var (selectedLayers, layerError) = await ResolveDatasetLayersAsync(collections, graphProvider, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var tileLimits = limitsOptions.Value.Tiles;
        var titleBase = BuildDatasetTitleBase(selectedLayers!);
        var querySuffix = BuildCollectionsQuerySuffix(collections, selectedLayers!);
        var tileQuerySuffix = BuildDatasetTileQuerySuffix(
            collections,
            selectedLayers!.Select(layer => layer.CollectionId).ToArray(),
            MaxCollectionsPerDatasetRasterTileRequest);
        // Landing pages advertise the unfiltered dataset as map tiles, regardless
        // of how many collections this caller can see. Explicit selections retain
        // their existing vector metadata when a single collection supports it.
        var advertiseVectorTiles = !string.IsNullOrWhiteSpace(collections) && selectedLayers!.Length == 1 &&
            await SupportsVectorTilesAsync(selectedLayers[0], context, cancellationToken).ConfigureAwait(false);
        var tilesets = BuildDatasetTileSetItems(titleBase, baseUrl, tileLimits, querySuffix, tileQuerySuffix, advertiseVectorTiles, tileMatrixSetRegistry).ToImmutableArray();
        return BuildTilesetsListResponse(
            request,
            $"{baseUrl}/ogc/tiles/tiles{querySuffix}",
            $"{baseUrl}/ogc/tiles",
            "Landing page",
            tilesets,
            outputFormat);
    }

    private static async Task<IResult> HandleGetDatasetTileset(
        string tileMatrixSetId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var collections = OgcCommonUtilities.GetQueryValue(request, "collections");
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.DatasetTilesetMetadata);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out _))
        {
            return CreateFormatError(context, f);
        }

        // The per-dataset tileset-metadata document is built for any registered gridset: the two
        // built-in pyramids keep the byte-identical static-descriptor path, while a custom
        // (operator-defined) gridset is advertised from its registered entry + geometry.
        if (!tileMatrixSetRegistry.TryGet(tileMatrixSetId, out var tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix set '{tileMatrixSetId}' not found.");
        }

        var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
        var (layers, layerError) = await ResolveDatasetLayersAsync(collections, graphProvider, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var tileLimits = limitsOptions.Value.Tiles;
        var querySuffix = BuildCollectionsQuerySuffix(collections, layers!);
        var tileQuerySuffix = BuildDatasetTileQuerySuffix(
            collections,
            layers!.Select(layer => layer.CollectionId).ToArray(),
            MaxCollectionsPerDatasetRasterTileRequest);
        var tilesetHref = $"{baseUrl}/ogc/tiles/tiles/{tileMatrixSetId}{querySuffix}";
        var tileTemplate = $"{baseUrl}/ogc/tiles/tiles/{tileMatrixSetId}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}{tileQuerySuffix}";
        var tileMatrixSetHref = $"{baseUrl}/ogc/tiles/tileMatrixSets/{tileMatrixSetId}";
        var geodataHref = layers!.Length == 1
            ? $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(layers[0].CollectionId)}"
            : $"{baseUrl}/ogc/features/collections";
        var geodataTitle = layers.Length == 1
            ? "Collection metadata"
            : "Collections metadata";
        var titleBase = BuildDatasetTitleBase(layers);
        var description = layers.Length == 1
            ? layers[0].Description
            : DescribeDatasetTiles(collections, layers.Length, MaxCollectionsPerDatasetRasterTileRequest);
        var advertiseVectorTiles = !string.IsNullOrWhiteSpace(collections) && layers.Length == 1 &&
            await SupportsVectorTilesAsync(layers[0], context, cancellationToken).ConfigureAwait(false);

        var (customEntry, customGeometry) = ResolveCustomTilesetGrid(tileMatrixSetEntry, tileMatrixSetRegistry, limitsOptions);

        var tileset = BuildTileset(
            titleBase,
            tilesetHref,
            tileTemplate,
            tileMatrixSetHref,
            geodataHref,
            geodataTitle,
            description,
            tileLimits,
            tileMatrixSetId,
            advertiseVectorTiles,
            customEntry,
            customGeometry);

        return OgcCommonUtilities.FormatMetadataResponse(tileset, OgcTilesJsonContext.Default.TileSet, outputFormat, "Tileset");
    }

    // Resolves the custom-gridset entry + geometry to advertise in a per-dataset/per-collection
    // tileset document. Returns (null, null) for the two built-in gridsets so BuildTileset keeps
    // the byte-identical static-descriptor path that the CITE snapshots depend on.
    private static (TileMatrixSetEntry? Entry, GridGeometry? Geometry) ResolveCustomTilesetGrid(
        TileMatrixSetEntry entry,
        ITileMatrixSetRegistry registry,
        IOptions<LimitsOptions> limitsOptions)
    {
        if (entry.IsBuiltIn)
        {
            return (null, null);
        }

        // Custom gridsets carry their own explicit levels (maxLevel is ignored for them).
        var maxLevel = Math.Max(0, limitsOptions.Value.Tiles.MaxTileZoom);
        return registry.TryGetGeometry(entry.Id, maxLevel, out var geometry)
            ? (entry, geometry)
            : (entry, null);
    }

    private static async Task<IResult> HandleGetDatasetTileItem(
        string tileMatrixSetId,
        string tileMatrix,
        int tileRow,
        int tileCol,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] ITileProvider tileProvider,
        [FromServices] IOptions<TileOptions> tileOptions,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        if (!TryRequireTenantContext(context, out var tenantError))
        {
            return tenantError!;
        }

        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var datetime = OgcCommonUtilities.GetQueryValue(request, "datetime");
        var subset = OgcCommonUtilities.GetQueryValue(request, "subset");
        var crs = OgcCommonUtilities.GetQueryValue(request, "crs");
        var subsetCrs = OgcCommonUtilities.GetQueryValue(request, "subset-crs");
        var collections = OgcCommonUtilities.GetQueryValue(request, "collections");

        return await HandleTileRequestAsync(
            tileMatrixSetId,
            tileMatrix,
            tileRow,
            tileCol,
            context,
            f,
            datetime,
            subset,
            crs,
            subsetCrs,
            OgcTilesUtilities.AllowedQueryParameters.DatasetTiles,
            cancellationToken => ResolveDatasetLayersAsync(collections, graphProvider, context, cancellationToken),
            tileProvider,
            tileOptions,
            limitsOptions,
            tileMatrixSetRegistry,
            defaultToRaster: true);
    }

    private static async Task<IResult> HandleGetCollectionTilesets(
        string collectionId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.Metadata);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out _))
        {
            return CreateFormatError(context, f);
        }

        var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolution = await ResolveCollectionLayer(context, snapshot, collectionId, missingCollectionIsBadRequest: false, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var layer = resolution.Layer!;
        var tileLimits = limitsOptions.Value.Tiles;
        var encodedCollectionId = Uri.EscapeDataString(collectionId);
        var advertiseVectorTiles = await SupportsVectorTilesAsync(layer, context, cancellationToken).ConfigureAwait(false);
        var tilesets = BuildTileSetItems(
            layer,
            baseUrl,
            tileLimits,
            advertiseVectorTiles,
            encodedCollectionId,
            tileMatrixSetRegistry).ToImmutableArray();
        return BuildTilesetsListResponse(
            request,
            $"{baseUrl}/ogc/tiles/collections/{encodedCollectionId}/tiles",
            $"{baseUrl}/ogc/tiles/collections/{encodedCollectionId}",
            "Collection",
            tilesets,
            outputFormat);
    }

    private static async Task<IResult> HandleGetCollectionTileset(
        string collectionId,
        string tileMatrixSetId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.Metadata);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out _))
        {
            return CreateFormatError(context, f);
        }

        // The per-collection tileset-metadata document is built for any registered gridset: the two
        // built-in pyramids keep the byte-identical static-descriptor path, while a custom
        // (operator-defined) gridset is advertised from its registered entry + geometry.
        if (!tileMatrixSetRegistry.TryGet(tileMatrixSetId, out var tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix set '{tileMatrixSetId}' not found.");
        }

        var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolution = await ResolveCollectionLayer(context, snapshot, collectionId, missingCollectionIsBadRequest: false, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var layer = resolution.Layer!;
        var tileLimits = limitsOptions.Value.Tiles;
        var encodedCollectionId = Uri.EscapeDataString(collectionId);
        var tilesetHref = $"{baseUrl}/ogc/tiles/collections/{encodedCollectionId}/tiles/{tileMatrixSetId}";
        var tileTemplate = $"{tilesetHref}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}";
        var tileMatrixSetHref = $"{baseUrl}/ogc/tiles/tileMatrixSets/{tileMatrixSetId}";

        var (customEntry, customGeometry) = ResolveCustomTilesetGrid(tileMatrixSetEntry, tileMatrixSetRegistry, limitsOptions);
        var advertiseVectorTiles = await SupportsVectorTilesAsync(layer, context, cancellationToken).ConfigureAwait(false);

        var tileset = BuildTileset(
            layer.DisplayName,
            tilesetHref,
            tileTemplate,
            tileMatrixSetHref,
            $"{baseUrl}/ogc/features/collections/{encodedCollectionId}",
            "Collection metadata",
            layer.Description,
            tileLimits,
            tileMatrixSetId,
            advertiseVectorTiles,
            customEntry,
            customGeometry);

        return OgcCommonUtilities.FormatMetadataResponse(tileset, OgcTilesJsonContext.Default.TileSet, outputFormat, "Tileset");
    }

    private static async Task<IResult> HandleGetCollectionTile(
        string collectionId,
        string tileMatrixSetId,
        string tileMatrix,
        int tileRow,
        int tileCol,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] ITileProvider tileProvider,
        [FromServices] IOptions<TileOptions> tileOptions,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        [FromServices] ITileMatrixSetRegistry tileMatrixSetRegistry)
    {
        if (!TryRequireTenantContext(context, out var tenantError))
        {
            return tenantError!;
        }

        var request = context.Request;
        var f = OgcCommonUtilities.GetQueryValue(request, "f");
        var datetime = OgcCommonUtilities.GetQueryValue(request, "datetime");
        var subset = OgcCommonUtilities.GetQueryValue(request, "subset");
        var crs = OgcCommonUtilities.GetQueryValue(request, "crs");
        var subsetCrs = OgcCommonUtilities.GetQueryValue(request, "subset-crs");

        return await HandleTileRequestAsync(
            tileMatrixSetId,
            tileMatrix,
            tileRow,
            tileCol,
            context,
            f,
            datetime,
            subset,
            crs,
            subsetCrs,
            OgcTilesUtilities.AllowedQueryParameters.Tiles,
            async cancellationToken =>
            {
                var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
                var resolution = await ResolveCollectionLayer(context, snapshot, collectionId, missingCollectionIsBadRequest: false, cancellationToken).ConfigureAwait(false);
                if (resolution.Error is not null)
                {
                    return (Array.Empty<TileRequestLayer>(), resolution.Error);
                }

                return (new[] { resolution.Layer! }, null);
            },
            tileProvider,
            tileOptions,
            limitsOptions,
            tileMatrixSetRegistry);
    }


    [LoggerMessage(
        EventId = 5101,
        Level = LogLevel.Error,
        Message = "Failed to generate OGC Tiles response for layers {LayerIds}, matrix set {TileMatrixSetId}, z={Zoom}, x={TileCol}, y={TileRow}.")]
    private static partial void LogTileResponseGenerationFailed(
        ILogger logger,
        string layerIds,
        string tileMatrixSetId,
        int zoom,
        int tileCol,
        int tileRow,
        Exception exception);


    private sealed record TileRequestLayer(
        string CollectionId,
        int PublicLayerId,
        int StorageLayerId,
        string DisplayName,
        string? Description,
        MetadataV2Object Resource,
        MetadataV2Layer Publication,
        MetadataV2Service Service,
        MetadataV2GraphSnapshot Snapshot)
    {
        public int SpatialReferenceSrid => Resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;

        public MetadataV2GeometryType GeometryType => Resource.ReadGeometryType();
    }

    private sealed record RasterTileLayerDraw
    {
        public required TileRenderer Renderer { get; init; }

        public required RasterTileRenderContext RenderContext { get; init; }

        public required TileRequestLayer Layer { get; init; }

        public required TemporalFilter? TemporalFilter { get; init; }
    }

    private readonly record struct TileRequestLayerResolution(TileRequestLayer? Layer, IResult? Error);

    internal readonly record struct RasterQueryProjection(
        TileBounds QueryBounds,
        int QuerySrid,
        int OutputSrid,
        int? RenderSourceSrid,
        int? RenderTargetSrid,
        bool UsesProviderTransform);
}
