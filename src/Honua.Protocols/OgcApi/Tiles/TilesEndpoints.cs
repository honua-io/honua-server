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
using NetTopologySuite.IO;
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

    private static async Task<IResult> HandleTileRequestAsync(
        string tileMatrixSetId,
        string tileMatrix,
        int tileRow,
        int tileCol,
        HttpContext context,
        string? format,
        string? datetime,
        string? subset,
        string? crs,
        string? subsetCrs,
        IReadOnlySet<string> allowedQueryParameters,
        Func<CancellationToken, Task<(TileRequestLayer[] Layers, IResult? Error)>> resolveLayersAsync,
        ITileProvider tileProvider,
        IOptions<TileOptions> tileOptions,
        IOptions<LimitsOptions> limitsOptions,
        ITileMatrixSetRegistry tileMatrixSetRegistry,
        bool defaultToRaster = false)
    {
        // Resolved from the request container rather than taken as a formal parameter:
        // this method and its callers are already at the
        // architecture-enforced endpoint injected-parameter ceiling (DependencyInjectionLimitsTests),
        // and FeatureProviderQueryRouter is optional (null in hosts/tests that never register a
        // secondary/additional provider), matching the DI-optional pattern already used for
        // OData/OGC API Features provider routing.
        var providerQueryRouter = context.RequestServices.GetService<FeatureProviderQueryRouter>();
        var request = context.Request;
        var validationError = OgcCommonUtilities.ValidateQueryParameters(request, allowedQueryParameters);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!string.IsNullOrWhiteSpace(format) &&
            !string.Equals(format, "mvt", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "png", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Requested tile format is not supported.");
        }

        var isRaster = OgcTilesUtilities.IsRasterTileFormat(format, request, defaultToRaster);
        if (isRaster)
        {
            if (!OgcTilesUtilities.AcceptsRasterTiles(request))
            {
                return StandardErrorHelpers.CreateNotAcceptable(context, "Requested tile format is not acceptable.");
            }
        }
        else if (!OgcTilesUtilities.AcceptsVectorTiles(request))
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested tile format is not acceptable.");
        }

        if (!tileMatrixSetRegistry.TryGet(tileMatrixSetId, out var tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix set '{tileMatrixSetId}' not found.");
        }

        var isGeographic = tileMatrixSetEntry.IsGeographic;

        if (!int.TryParse(tileMatrix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zoomLevel))
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Invalid tile matrix '{tileMatrix}'.");
        }

        var tileOptionsValue = tileOptions.Value;
        var tileLimits = limitsOptions.Value.Tiles;

        // Resolve the grid geometry. Built-in gridsets generate levels for the configured zoom
        // range and are still subject to the server-wide tile-zoom limits; custom gridsets are
        // validated against their own configured level set.
        if (!tileMatrixSetRegistry.TryGetGeometry(tileMatrixSetEntry.Id, Math.Max(0, tileLimits.MaxTileZoom), out var gridGeometry))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix set '{tileMatrixSetId}' not found.");
        }

        bool validCoords;
        if (tileMatrixSetEntry.IsBuiltIn)
        {
            if (zoomLevel < tileLimits.MinTileZoom || zoomLevel > tileLimits.MaxTileZoom)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix '{tileMatrix}' is outside supported range.");
            }

            validCoords = isGeographic
                ? TileMath.ValidateTileCoordinatesGeographic(tileCol, tileRow, zoomLevel)
                : TileMath.ValidateTileCoordinates(tileCol, tileRow, zoomLevel);
        }
        else
        {
            if (gridGeometry.FindLevel(zoomLevel) is not { } customLevel)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Tile matrix '{tileMatrix}' is outside supported range.");
            }

            validCoords = tileCol >= 0 && tileRow >= 0 &&
                tileCol < customLevel.MatrixWidth && tileRow < customLevel.MatrixHeight;
        }

        if (!validCoords)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Invalid tile coordinates: row={tileRow}, col={tileCol}, matrix={tileMatrix}.");
        }

        var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
        var (layers, layerError) = await resolveLayersAsync(cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        if (layers.Length == 0)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Collection not found.");
        }

        if (!defaultToRaster &&
            layers.Length == 1 &&
            !await SupportsVectorTilesAsync(layers[0], context, cancellationToken).ConfigureAwait(false))
        {
            defaultToRaster = true;
            isRaster = OgcTilesUtilities.IsRasterTileFormat(format, request, defaultToRaster);
            if (isRaster && !OgcTilesUtilities.AcceptsRasterTiles(request))
            {
                return StandardErrorHelpers.CreateNotAcceptable(context, "Requested tile format is not acceptable.");
            }
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.TileGeneration, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcTiles);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, string.Join(",", layers.Select(candidate => candidate.PublicLayerId)));
        activity?.SetTag("honua.layer_count", layers.Length);
        activity?.SetTag(HonuaTelemetry.Tags.TileZ, zoomLevel);
        activity?.SetTag(HonuaTelemetry.Tags.TileX, tileCol);
        activity?.SetTag(HonuaTelemetry.Tags.TileY, tileRow);

        var logger = context.RequestServices
            .GetService<ILoggerFactory>()?
            .CreateLogger(typeof(TilesEndpoints));

        try
        {
            var validationResult = ValidateTileQueryParameters(
                context,
                layers,
                datetime,
                subset,
                crs,
                subsetCrs,
                tileMatrixSetEntry,
                out var temporalFilters,
                out var verticalSelections);
            if (validationResult is not null)
            {
                return validationResult;
            }

            if (isRaster && layers.Length > MaxCollectionsPerDatasetRasterTileRequest)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"PNG dataset tiles support at most {MaxCollectionsPerDatasetRasterTileRequest} collections per request. Narrow the request with the collections parameter.");
            }

            // Dataset MVT composition is not supported. Reject before resolving a provider so
            // mixed routed collections can never be executed through the first layer's bound
            // connection. Multi-collection metadata advertises only the PNG path.
            if (!isRaster && layers.Length > 1)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Dataset vector tiles currently support only a single collection selection. Request one collection or use PNG tiles.");
            }

            var layer = layers[0];

            // DOCUMENTED DIVERGENCE: the vertical (elevation) selection parsed from
            // `subset=Z(...)` is RECORDED here (threaded into the raster/vector handlers,
            // telemetry-tagged) but does NOT change the rendered/queried output — there is no
            // Z-aware vector or raster source yet. This is an intentional, honest divergence
            // per AGENTS.md ("intentionally diverges" rule): the vertical axis is accepted and
            // recorded while unknown axes are still rejected (CITE guard). Applying the
            // Z-slice to a Zarr datacube render is deferred. Direct endpoint tests cover this
            // record-but-don't-render behavior.

            // Tile envelope in the gridset CRS. For the two built-ins this is byte-identical to
            // the legacy TileMath.GetTileBounds / GetTileBoundsGeographic output (the registry
            // seeds those geometries from the same formulas); for custom gridsets the envelope is
            // derived from the configured origin / cell size.
            var tileBounds = gridGeometry.GetTileBounds(tileCol, tileRow, zoomLevel);
            if (tileBounds is null)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Invalid tile coordinates: row={tileRow}, col={tileCol}, matrix={tileMatrix}.");
            }

            var filterSrid = gridGeometry.Srid;

            // Raster (PNG) tile path
            if (isRaster)
            {
                var renderContext = new RasterTileRenderContext(
                    tileBounds,
                    filterSrid,
                    tileLimits,
                    tileOptionsValue,
                    activity,
                    tileMatrixSetEntry.Id);

                return layers.Length == 1
                    ? await HandleRasterTileAsync(
                        context,
                        layer,
                        renderContext,
                        GetTemporalFilterForLayer(layer, temporalFilters),
                        GetVerticalSelectionForLayer(layer, verticalSelections),
                        providerQueryRouter,
                        cancellationToken)
                    : await HandleDatasetRasterTileAsync(
                        context,
                        layers,
                        renderContext,
                        temporalFilters,
                        providerQueryRouter,
                        cancellationToken);
            }

            // Vector tile path. Built-in gridsets render against the standard WebMercatorQuad /
            // WorldCRS84Quad pyramids (gridGeometry stays null so the byte-identical built-in MVT
            // path is used). Operator-defined custom gridsets now also serve vector tiles:
            // the resolved gridGeometry is threaded into the MVT provider, which derives the tile
            // envelope and target SRID from the gridset and reprojects the stored geometry into the
            // gridset CRS (ST_Transform).
            var vectorGridGeometry = tileMatrixSetEntry.IsBuiltIn ? null : gridGeometry;

            // Record-but-don't-render the vertical selection (see the documented divergence above):
            // tag it on the trace; the vector query itself is unchanged because there is no Z-aware
            // vector source yet (deferred Shape B).
            if (GetVerticalSelectionForLayer(layer, verticalSelections) is { } vectorVerticalSelection)
            {
                activity?.SetTag("honua.tile.vertical_selection", vectorVerticalSelection.RawValue);
            }

            var (resolvedTileProvider, tileProviderError) = await ResolveTileProviderAsync(
                context, layer, tileProvider, providerQueryRouter, cancellationToken).ConfigureAwait(false);
            if (tileProviderError is not null)
            {
                return tileProviderError;
            }

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
            return await VectorTileExecution.ExecuteAsync(
                context,
                resolvedTileProvider!,
                layer.StorageLayerId,
                tileCol,
                tileRow,
                zoomLevel,
                await VectorTileQuery.ForLayerAsync(
                    context,
                    layer.Resource,
                    CreateVectorTileQuery(
                        layer.SpatialReferenceSrid,
                        isGeographic,
                        temporalFilter: GetTemporalFilterForLayer(layer, temporalFilters),
                        gridGeometry: vectorGridGeometry)).ConfigureAwait(false),
                tileOptionsValue,
                tileLimits,
                cancellationToken,
                activity,
                serviceId: "OgcApiTiles",
                layerId: layer.CollectionId,
                tileMatrixSetId: tileMatrixSetEntry.Id,
                gridGeometry: vectorGridGeometry);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level tile request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            if (logger != null)
            {
                LogTileResponseGenerationFailed(
                    logger,
                    string.Join(",", layers.Select(candidate => candidate.PublicLayerId)),
                    tileMatrixSetId,
                    zoomLevel,
                    tileCol,
                    tileRow,
                    ex);
            }
            return StandardErrorHelpers.CreateReadFailure(context, ex, "An error occurred while generating the requested tile.");
        }
    }

    private static async Task<IResult> HandleRasterTileAsync(
        HttpContext context,
        TileRequestLayer layer,
        RasterTileRenderContext renderContext,
        TemporalFilter? temporalFilter,
        VerticalSelection? verticalSelection,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var bounds = renderContext.Bounds;
        var filterSrid = renderContext.FilterSrid;
        var tileLimits = renderContext.TileLimits;
        var tileOptionsValue = renderContext.TileOptions;
        var activity = renderContext.Activity;
        var tileset = new TilesetAddress("OgcApiTiles", layer.CollectionId, renderContext.TileMatrixSetId);
        SharedCacheResponse.UseTileset(context, tileOptionsValue, tileset);

        // Record-but-don't-render the vertical selection (see the documented divergence at
        // the raster/vector dispatch). The feature query below is unchanged — there is no
        // Z-aware raster source yet (the Zarr datacube Z-slice render is deferred).
        if (verticalSelection is { } selection)
        {
            activity?.SetTag("honua.tile.vertical_selection", selection.RawValue);
        }

        var usesRoutedReader = TileFeatureProviderResolver.RequiresRouting(layer.Snapshot, layer.Publication);
        var readerResolution = await ResolveFeatureReaderAsync(
            layer,
            context.RequestServices.GetRequiredService<IFeatureReader>(),
            providerQueryRouter,
            cancellationToken).ConfigureAwait(false);
        var sourceSrid = usesRoutedReader
            ? readerResolution.StorageSrid ?? layer.SpatialReferenceSrid
            : filterSrid;
        var tileCanvas = await TileRenderer.CreateCanvasAsync(context, (bounds, filterSrid), cancellationToken).ConfigureAwait(false);
        var stylePlan = await ResolveTileStylePlanAsync(context, layer, cancellationToken).ConfigureAwait(false);
        if (!StyleTranslator.IsAnyLayerInZoomRange(stylePlan.StyleLayers, tileCanvas.Zoom))
        {
            return EmptyRasterTile(activity);
        }

        var projection = CreateRasterQueryProjection(
            TileRenderer.BufferForQuery(bounds, filterSrid), filterSrid, sourceSrid, usesRoutedReader);
        var spatialFilter = CreateBboxSpatialFilter(projection.QueryBounds, projection.QuerySrid);

        var featureQuery = new FeatureQuery
        {
            SpatialFilter = spatialFilter,
            SpatialReferenceSrid = usesRoutedReader ? sourceSrid : layer.SpatialReferenceSrid,
            OutputSrid = projection.OutputSrid,
            Limit = tileLimits.MaxFeaturesPerTile > 0 ? tileLimits.MaxFeaturesPerTile : 10_000,
            TemporalFilter = temporalFilter
        };

        QueryResult<Feature> queryResult;
        try
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
            queryResult = await readerResolution.Reader.QueryAsync(
                layer.StorageLayerId,
                featureQuery,
                cancellationToken);
        }
        catch (NotSupportedException) when (projection.UsesProviderTransform)
        {
            return CreateUnsupportedRasterCrsResult(context, layer.CollectionId, sourceSrid, filterSrid);
        }

        if (queryResult.Items.Length == 0)
        {
            return EmptyRasterTile(activity);
        }

        var imageBytes = TileRenderer.RenderTilePng(
            [
                new TileRenderer.TileRenderLayer(queryResult.Items, layer.GeometryType, stylePlan.StyleLayers)
                {
                    SourceSrid = projection.RenderSourceSrid,
                    TargetSrid = projection.RenderTargetSrid
                }
            ],
            tileCanvas);

        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, queryResult.Items.Length);
        activity?.SetTag("honua.tile.bytes", imageBytes.Length);
        activity?.SetTag("honua.tile.format", "png");

        return Results.Bytes(imageBytes, MediaTypes.Png);
    }

    private static async Task<IResult> HandleDatasetRasterTileAsync(
        HttpContext context,
        TileRequestLayer[] layers,
        RasterTileRenderContext renderContext,
        IReadOnlyDictionary<int, TemporalFilter?> temporalFilters,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var bounds = renderContext.Bounds;
        var filterSrid = renderContext.FilterSrid;
        var tileLimits = renderContext.TileLimits;
        var tileOptionsValue = renderContext.TileOptions;
        var activity = renderContext.Activity;
        if (layers.Length > 0)
        {
            var tileset = new TilesetAddress("OgcApiTiles", layers[0].CollectionId, renderContext.TileMatrixSetId);
            SharedCacheResponse.UseTileset(context, tileOptionsValue, tileset);
        }

        var fallbackFeatureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var tileCanvas = await TileRenderer.CreateCanvasAsync(context, (bounds, filterSrid), cancellationToken).ConfigureAwait(false);
        var renderedLayers = new List<TileRenderer.TileRenderLayer>(layers.Length);
        var remainingBudget = tileLimits.MaxFeaturesPerTile > 0 ? tileLimits.MaxFeaturesPerTile : 10_000;
        var totalFeatureCount = 0;

        foreach (var layer in layers)
        {
            if (remainingBudget <= 0)
            {
                break;
            }

            // Routed per layer: a multi-collection dataset raster tile request can mix
            // primary- and secondary-provider-backed collections, so each layer's reader must be
            // resolved independently rather than sharing one DI-registered primary reader.
            var stylePlan = await ResolveTileStylePlanAsync(context, layer, cancellationToken).ConfigureAwait(false);
            if (!StyleTranslator.IsAnyLayerInZoomRange(stylePlan.StyleLayers, tileCanvas.Zoom))
            {
                continue;
            }

            var usesRoutedReader = TileFeatureProviderResolver.RequiresRouting(layer.Snapshot, layer.Publication);
            var readerResolution = await ResolveFeatureReaderAsync(
                layer,
                fallbackFeatureReader,
                providerQueryRouter,
                cancellationToken).ConfigureAwait(false);
            var sourceSrid = usesRoutedReader
                ? readerResolution.StorageSrid ?? layer.SpatialReferenceSrid
                : filterSrid;
            var projection = CreateRasterQueryProjection(
                TileRenderer.BufferForQuery(bounds, filterSrid), filterSrid, sourceSrid, usesRoutedReader);
            var spatialFilter = CreateBboxSpatialFilter(projection.QueryBounds, projection.QuerySrid);
            var featureQuery = new FeatureQuery
            {
                SpatialFilter = spatialFilter,
                SpatialReferenceSrid = usesRoutedReader ? sourceSrid : layer.SpatialReferenceSrid,
                OutputSrid = projection.OutputSrid,
                Limit = remainingBudget,
                TemporalFilter = GetTemporalFilterForLayer(layer, temporalFilters)
            };

            QueryResult<Feature> queryResult;
            try
            {
                using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
                queryResult = await readerResolution.Reader.QueryAsync(
                    layer.StorageLayerId,
                    featureQuery,
                    cancellationToken);
            }
            catch (NotSupportedException) when (projection.UsesProviderTransform)
            {
                return CreateUnsupportedRasterCrsResult(context, layer.CollectionId, sourceSrid, filterSrid);
            }

            if (queryResult.Items.Length == 0)
            {
                continue;
            }

            renderedLayers.Add(new TileRenderer.TileRenderLayer(queryResult.Items, layer.GeometryType, stylePlan.StyleLayers)
            {
                SourceSrid = projection.RenderSourceSrid,
                TargetSrid = projection.RenderTargetSrid
            });
            totalFeatureCount += queryResult.Items.Length;
            remainingBudget -= queryResult.Items.Length;
        }

        if (renderedLayers.Count == 0)
        {
            return EmptyRasterTile(activity);
        }

        var imageBytes = TileRenderer.RenderTilePng(renderedLayers, tileCanvas);

        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, totalFeatureCount);
        activity?.SetTag("honua.tile.bytes", imageBytes.Length);
        activity?.SetTag("honua.tile.format", "png");

        return Results.Bytes(imageBytes, MediaTypes.Png);
    }

    private static IResult EmptyRasterTile(Activity? activity)
    {
        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, 0);
        return Results.NoContent();
    }

    private static Task<RasterMapRenderingPipeline.RasterStylePlan> ResolveTileStylePlanAsync(
        HttpContext context,
        TileRequestLayer layer,
        CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var styleSources = new RasterStyleSources(
            services.GetService<ILayerStyleCatalog>(),
            services.GetService<IGeoServicesStyleConverter>());
        return RasterMapRenderingPipeline.GetRasterStylePlanAsync(
            styleSources,
            layer.Resource,
            layer.StorageLayerId,
            cancellationToken);
    }

    private static FeatureQuery CreateVectorTileQuery(
        int spatialReferenceSrid,
        bool isGeographic,
        TemporalFilter? temporalFilter,
        GridGeometry? gridGeometry = null)
        => VectorTileExecution.CreateQuery(
            spatialReferenceSrid,
            temporalFilter: temporalFilter) with
        {
            // For built-in pyramids the MVT provider keys off OutputSrid (4326 → geographic path,
            // else WebMercator). For custom gridsets the provider derives the target SRID
            // from the gridGeometry instead, but we still advertise the gridset SRID here so the
            // filter-transform branch sees the correct storage→gridset reprojection.
            OutputSrid = gridGeometry is not null
                ? gridGeometry.Srid
                : (isGeographic ? 4326 : 3857)
        };

    private static SpatialFilter CreateBboxSpatialFilter(TileBounds bounds, int srid)
    {
        if (SpatialReference.Create(srid).IsGeographic && bounds.XMin > bounds.XMax)
        {
            var geometryFactory = NtsGeometryServices.Instance.CreateGeometryFactory(srid);
            var westernHemisphere = geometryFactory.CreatePolygon(
            [
                new Coordinate(bounds.XMin, bounds.YMin),
                new Coordinate(180.0, bounds.YMin),
                new Coordinate(180.0, bounds.YMax),
                new Coordinate(bounds.XMin, bounds.YMax),
                new Coordinate(bounds.XMin, bounds.YMin)
            ]);
            var easternHemisphere = geometryFactory.CreatePolygon(
            [
                new Coordinate(-180.0, bounds.YMin),
                new Coordinate(bounds.XMax, bounds.YMin),
                new Coordinate(bounds.XMax, bounds.YMax),
                new Coordinate(-180.0, bounds.YMax),
                new Coordinate(-180.0, bounds.YMin)
            ]);

            var multiPolygon = geometryFactory.CreateMultiPolygon([westernHemisphere, easternHemisphere]);
            // WKBWriter is not documented as thread-safe; construct per call like
            // the other writer call sites in this slice (antimeridian path only).
            return SpatialFilter.Create(new WKBWriter().Write(multiPolygon), SpatialRelationship.Intersects, srid);
        }

        return SpatialFilterHelpers.CreateBboxSpatialFilter(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax, srid);
    }

    internal static RasterQueryProjection CreateRasterQueryProjection(
        TileBounds bounds,
        int filterSrid,
        int sourceSrid,
        bool usesRoutedReader)
    {
        if (!usesRoutedReader)
        {
            return new RasterQueryProjection(
                bounds,
                filterSrid,
                filterSrid,
                RenderSourceSrid: null,
                RenderTargetSrid: null,
                UsesProviderTransform: false);
        }

        try
        {
            return new RasterQueryProjection(
                TransformTileBounds(bounds, filterSrid, sourceSrid),
                sourceSrid,
                sourceSrid,
                RenderSourceSrid: sourceSrid,
                RenderTargetSrid: filterSrid,
                UsesProviderTransform: false);
        }
        catch (NotSupportedException)
        {
            // The shared in-memory transformer intentionally supports only WGS84/Web Mercator.
            // Keep the tile envelope in the tile-matrix CRS and let capable routed providers
            // (notably PostGIS and DuckDB) transform the filter and returned geometry in SQL.
            return new RasterQueryProjection(
                bounds,
                filterSrid,
                filterSrid,
                RenderSourceSrid: null,
                RenderTargetSrid: null,
                UsesProviderTransform: true);
        }
    }

    private static IResult CreateUnsupportedRasterCrsResult(
        HttpContext context,
        string collectionId,
        int sourceSrid,
        int filterSrid)
        => StandardErrorHelpers.CreateBadRequest(
            context,
            $"Collection '{collectionId}' cannot render raster tiles from SRID " +
            $"{sourceSrid} into tile-matrix SRID {filterSrid}.");

    private static TileBounds TransformTileBounds(TileBounds bounds, int fromSrid, int toSrid)
    {
        var transformed = CoordinateTransformer.TransformExtent(
            new RenderExtent(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax),
            fromSrid,
            toSrid);
        return new TileBounds(
            transformed.MinX,
            transformed.MinY,
            transformed.MaxX,
            transformed.MaxY);
    }

    private static IEnumerable<TileSetItem> BuildDatasetTileSetItems(
        string titleBase,
        string baseUrl,
        TileLimits tileLimits,
        string querySuffix,
        string tileQuerySuffix,
        bool advertiseVectorTiles,
        ITileMatrixSetRegistry? registry = null)
    {
        foreach (var descriptor in OgcTileMatrixSetDescriptors.Supported)
        {
            yield return BuildTileSetItemCore(
                $"{titleBase} ({descriptor.Id})",
                $"{baseUrl}/ogc/tiles/tiles/{descriptor.Id}{querySuffix}",
                $"{baseUrl}/ogc/tiles/tiles/{descriptor.Id}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}{tileQuerySuffix}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{descriptor.Id}",
                "Dataset tileset metadata",
                tileLimits,
                descriptor,
                advertiseVectorTiles);
        }

        // Append any operator-defined custom gridsets after the two built-ins. Default
        // deployments configure none, so the CITE snapshot list output stays byte-identical.
        foreach (var (entry, geometry) in EnumerateCustomGrids(registry, tileLimits))
        {
            yield return BuildCustomTileSetItem(
                $"{titleBase} ({entry.Id})",
                $"{baseUrl}/ogc/tiles/tiles/{entry.Id}{querySuffix}",
                $"{baseUrl}/ogc/tiles/tiles/{entry.Id}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}{tileQuerySuffix}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{entry.Id}",
                "Dataset tileset metadata",
                entry,
                geometry,
                advertiseVectorTiles);
        }
    }

    private static IEnumerable<TileSetItem> BuildTileSetItems(
        TileRequestLayer layer,
        string baseUrl,
        TileLimits tileLimits,
        bool advertiseVectorTiles,
        string? encodedCollectionId = null,
        ITileMatrixSetRegistry? registry = null)
    {
        var collectionId = encodedCollectionId ?? Uri.EscapeDataString(layer.CollectionId);

        foreach (var descriptor in OgcTileMatrixSetDescriptors.Supported)
        {
            var href = $"{baseUrl}/ogc/tiles/collections/{collectionId}/tiles/{descriptor.Id}";
            yield return BuildTileSetItemCore(
                $"{layer.DisplayName} ({descriptor.Id})",
                href,
                $"{href}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{descriptor.Id}",
                "Tileset metadata",
                tileLimits,
                descriptor,
                advertiseVectorTiles);
        }

        // Append any operator-defined custom gridsets after the two built-ins. Default
        // deployments configure none, so the CITE snapshot list output stays byte-identical.
        foreach (var (entry, geometry) in EnumerateCustomGrids(registry, tileLimits))
        {
            var href = $"{baseUrl}/ogc/tiles/collections/{collectionId}/tiles/{entry.Id}";
            yield return BuildCustomTileSetItem(
                $"{layer.DisplayName} ({entry.Id})",
                href,
                $"{href}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{entry.Id}",
                "Tileset metadata",
                entry,
                geometry,
                advertiseVectorTiles);
        }
    }

    // Yields each registered custom (non-built-in) gridset paired with its resolved geometry.
    private static IEnumerable<(TileMatrixSetEntry Entry, GridGeometry? Geometry)> EnumerateCustomGrids(
        ITileMatrixSetRegistry? registry,
        TileLimits tileLimits)
    {
        if (registry is null)
        {
            yield break;
        }

        var maxLevel = Math.Max(0, tileLimits.MaxTileZoom);
        foreach (var entry in registry.All)
        {
            if (entry.IsBuiltIn)
            {
                continue;
            }

            yield return registry.TryGetGeometry(entry.Id, maxLevel, out var geometry)
                ? (entry, geometry)
                : (entry, null);
        }
    }

    private static TileSetItem BuildCustomTileSetItem(
        string title,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string selfLinkTitle,
        TileMatrixSetEntry entry,
        GridGeometry? geometry,
        bool advertiseVectorTiles)
    {
        var matrixLimits = geometry is { } resolved
            ? OgcTilesUtilities.BuildTileMatrixSetLimits(resolved)
            : ImmutableArray<TileMatrixSetLimit>.Empty;
        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: selfLinkTitle),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"));

        return new TileSetItem
        {
            Title = title,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = entry.Crs,
            TileMatrixSetId = entry.Id,
            TileMatrixSetUri = entry.Uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links
        };
    }

    private static TileSetItem BuildTileSetItemCore(
        string title,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string selfLinkTitle,
        TileLimits tileLimits,
        OgcTileMatrixSetDescriptor descriptor,
        bool advertiseVectorTiles = true)
    {
        var isGeographic = OgcTilesUtilities.IsWorldCrs84Quad(descriptor.Id);
        var matrixLimits = isGeographic
            ? OgcTilesUtilities.BuildWorldCrs84QuadLimits(tileLimits)
            : BuildTileMatrixSetLimits(tileLimits);
        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: selfLinkTitle),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"));

        return new TileSetItem
        {
            Title = title,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = descriptor.Crs,
            TileMatrixSetId = descriptor.Id,
            TileMatrixSetUri = descriptor.Uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links
        };
    }

    private static TileSet BuildTileset(
        string titleBase,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string geodataHref,
        string geodataTitle,
        string? description,
        TileLimits tileLimits,
        string tileMatrixSetId,
        bool advertiseVectorTiles = true,
        TileMatrixSetEntry? customEntry = null,
        GridGeometry? customGeometry = null)
    {
        // Built-in gridsets (WebMercatorQuad / WorldCRS84Quad) keep the exact static-descriptor +
        // formula-driven limit path so the per-dataset/per-collection tileset documents stay
        // byte-identical for the CITE snapshots. A custom (operator-defined) gridset is advertised
        // from its registered TileMatrixSetEntry (CRS/URI) and its own grid geometry (full-coverage
        // per-level limits).
        string crs;
        string uri;
        ImmutableArray<TileMatrixSetLimit> matrixLimits;
        if (customEntry is { IsBuiltIn: false } entry)
        {
            crs = entry.Crs;
            uri = entry.Uri;
            matrixLimits = customGeometry is { } geometry
                ? OgcTilesUtilities.BuildTileMatrixSetLimits(geometry)
                : ImmutableArray<TileMatrixSetLimit>.Empty;
        }
        else
        {
            if (!OgcTileMatrixSetDescriptors.TryGet(tileMatrixSetId, out var descriptor))
            {
                throw new InvalidOperationException($"Unsupported tile matrix set '{tileMatrixSetId}'.");
            }

            crs = descriptor.Crs;
            uri = descriptor.Uri;
            var isGeographic = OgcTilesUtilities.IsWorldCrs84Quad(tileMatrixSetId);
            matrixLimits = isGeographic
                ? OgcTilesUtilities.BuildWorldCrs84QuadLimits(tileLimits)
                : BuildTileMatrixSetLimits(tileLimits);
        }

        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: $"{titleBase} tileset"),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"),
            Link.Create(
                href: geodataHref,
                rel: RelationTypes.Geodata,
                type: MediaTypes.Json,
                title: geodataTitle)
        );

        return new TileSet
        {
            Title = $"{titleBase} ({tileMatrixSetId})",
            Description = description,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = crs,
            TileMatrixSetId = tileMatrixSetId,
            TileMatrixSetUri = uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links,
            MediaTypes = advertiseVectorTiles
                ? ImmutableArray.Create(MediaTypes.Mvt, MediaTypes.Png)
                : ImmutableArray.Create(MediaTypes.Png)
        };
    }

    private static IResult BuildTilesetsListResponse(
        HttpRequest request,
        string tilesetsPath,
        string parentHref,
        string parentTitle,
        ImmutableArray<TileSetItem> tilesets,
        string outputFormat)
    {
        var links = OgcCommonUtilities.BuildFormatLinks(
                request,
                tilesetsPath,
                outputFormat,
                OgcCommonUtilities.MetadataFormats,
                "Tilesets")
            .ToBuilder();

        links.Add(Link.Create(
            href: parentHref,
            rel: "parent",
            type: MediaTypes.Json,
            title: parentTitle));

        var response = new TileSetsList
        {
            Tilesets = tilesets,
            Links = links.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(response, OgcTilesJsonContext.Default.TileSetsList, outputFormat, "Tilesets");
    }

    private static ImmutableArray<TileMatrixSetLimit> BuildTileMatrixSetLimits(TileLimits limits)
        => OgcTilesUtilities.BuildWebMercatorQuadLimits(limits);

    private static async Task<(TileRequestLayer[] Layers, IResult? Error)> ResolveDatasetLayersAsync(
        string? collections,
        IMetadataV2GraphProvider graphProvider,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(collections))
        {
            var accessibleLayersByResource = new Dictionary<string, TileRequestLayer>(StringComparer.Ordinal);
            var requiresAuth = false;
            var hasDenied = false;

            foreach (var publication in snapshot.Graph.Publications)
            {
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
                    !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiTilesProtocol))
                {
                    continue;
                }

                var resource = snapshot.ResolveResource(publication);
                if (!snapshot.IsRoutable(publication))
                {
                    continue;
                }
                if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource!, service))
                {
                    continue;
                }

                // Tiles are a read surface: consult the per-operation resolver for
                // the query grant first, matching ResolveCollectionLayer so
                // both tile routes enforce the same authorization.
                var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                    context,
                    resource!,
                    service,
                    AuthorizationOperation.Query,
                    cancellationToken).ConfigureAwait(false);

                if (decision.IsAllowed
                    && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                        context, resource!, cancellationToken).ConfigureAwait(false) is { } callerResource)
                {
                    var layer = CreateTileRequestLayer(snapshot, publication, service, callerResource);
                    if (layer is not null &&
                        (!accessibleLayersByResource.TryGetValue(callerResource.Metadata.Id, out var existing) ||
                         (publication.IsPrimary && !existing.Publication.IsPrimary)))
                    {
                        accessibleLayersByResource[callerResource.Metadata.Id] = layer;
                    }
                    continue;
                }

                hasDenied = true;
                if (decision.RequiresAuthentication)
                {
                    requiresAuth = true;
                }
            }

            var accessibleLayersArray = accessibleLayersByResource.Values
                .OrderBy(layer => layer.PublicLayerId)
                .ThenBy(layer => layer.CollectionId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (accessibleLayersArray.Length == 0)
            {
                if (hasDenied)
                {
                    return (Array.Empty<TileRequestLayer>(), requiresAuth
                        ? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage)
                        : StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
                }

                return (Array.Empty<TileRequestLayer>(), StandardErrorHelpers.CreateNotFound(context, "No collections are available."));
            }

            return (accessibleLayersArray, null);
        }

        if (!TryParseCollectionIds(collections, out var collectionIds, out var parseError))
        {
            return (Array.Empty<TileRequestLayer>(), StandardErrorHelpers.CreateBadRequest(context, parseError ?? "Invalid collections parameter."));
        }

        var selectedLayers = new List<TileRequestLayer>(collectionIds.Length);
        foreach (var collectionId in collectionIds)
        {
            var resolution = await ResolveCollectionLayer(context, snapshot, collectionId, missingCollectionIsBadRequest: true, cancellationToken).ConfigureAwait(false);
            if (resolution.Error is not null)
            {
                return (Array.Empty<TileRequestLayer>(), resolution.Error);
            }

            selectedLayers.Add(resolution.Layer!);
        }

        return (selectedLayers
            .OrderBy(layer => layer.PublicLayerId)
            .ThenBy(layer => layer.CollectionId, StringComparer.OrdinalIgnoreCase)
            .ToArray(), null);
    }

    private static bool TryParseCollectionIds(string collections, out string[] collectionIds, out string? error)
    {
        collectionIds = Array.Empty<string>();
        error = null;

        if (HasEmptyCommaSeparatedToken(collections))
        {
            error = "Invalid collections parameter.";
            return false;
        }

        var values = collections.Split(',', StringSplitOptions.TrimEntries);
        if (values.Length == 0)
        {
            error = "Invalid collections parameter.";
            return false;
        }

        var parsedIds = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in (values).Select(rawValue => ExtractCollectionId(rawValue)))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                error = "Invalid collections parameter.";
                return false;
            }

            parsedIds.Add(value);
            if (parsedIds.Count > MaxCollectionsPerDatasetRasterTileRequest)
            {
                error = $"At most {MaxCollectionsPerDatasetRasterTileRequest} collections may be requested per dataset tile request.";
                return false;
            }
        }

        if (parsedIds.Count == 0)
        {
            error = "Invalid collections parameter.";
            return false;
        }

        collectionIds = parsedIds.ToArray();

        return true;
    }

    private static async Task<TileRequestLayerResolution> ResolveCollectionLayer(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        string collectionId,
        bool missingCollectionIsBadRequest,
        CancellationToken cancellationToken)
    {
        if (int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return await ResolveNumericCollectionLayer(context, (snapshot, collectionId, missingCollectionIsBadRequest), cancellationToken).ConfigureAwait(false);
        }

        var publication = FindCollectionPublication(context, snapshot, collectionId, requireProtocol: true, out var service);
        if (publication is null || service is null)
        {
            var existsWithoutProtocol = FindCollectionPublication(context, snapshot, collectionId, requireProtocol: false, out _) is not null;
            var error = existsWithoutProtocol || !missingCollectionIsBadRequest
                ? StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.")
                : StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.");
            return new TileRequestLayerResolution(null, error);
        }

        var resource = snapshot.ResolveResource(publication);
        if (resource is null)
        {
            var error = missingCollectionIsBadRequest
                ? StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.")
                : StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
            return new TileRequestLayerResolution(null, error);
        }

        // Tiles are a read surface: consult the per-operation resolver for the
        // query grant first, falling back to the coarse AccessPolicy.
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return new TileRequestLayerResolution(null, accessError);
        }

        SharedCacheResponse.UsePublication(context, service, publication);
        var layer = CreateTileRequestLayer(snapshot, publication, service, resource);
        if (layer is null)
        {
            return new TileRequestLayerResolution(
                null,
                StandardErrorHelpers.CreateInternalServerError(
                    context,
                    $"Collection '{collectionId}' is not bound to a storage layer."));
        }

        return new TileRequestLayerResolution(layer, null);
    }

    private static async Task<TileRequestLayerResolution> ResolveNumericCollectionLayer(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, string CollectionId, bool MissingIsBadRequest) lookup,
        CancellationToken cancellationToken)
    {
        var snapshot = lookup.Snapshot;
        var collectionId = lookup.CollectionId;
        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, collectionId, snapshot, requiredProtocol: OgcApiTilesProtocol,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            var error = lookup.MissingIsBadRequest && validation.Publication is null &&
                validation.ErrorResult is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound }
                ? StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.")
                : validation.ErrorResult;
            return new TileRequestLayerResolution(null, error);
        }

        var layer = CreateTileRequestLayer(snapshot, validation.Publication!, validation.Service!, validation.Resource!);
        return new TileRequestLayerResolution(layer, layer is null
            ? StandardErrorHelpers.CreateInternalServerError(context, $"Collection '{collectionId}' is not bound to a storage layer.")
            : null);
    }

    private static MetadataV2Layer? FindCollectionPublication(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        string collectionId,
        bool requireProtocol,
        out MetadataV2Service? service)
    {
        service = null;
        var selected = SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => string.Equals(
                LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, snapshot.ResolveResource(publication)),
                collectionId,
                StringComparison.OrdinalIgnoreCase));
        selected ??= SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => string.Equals(publication.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        selected ??= SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => MatchesCollectionId(snapshot, publication, collectionId));
        if (selected is null ||
            !snapshot.Index.ServicesById.TryGetValue(selected.ServiceId, out service))
        {
            return null;
        }

        return selected;
    }

    private static MetadataV2Layer? SelectTileCollectionPublication(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        bool requireProtocol,
        Func<MetadataV2Layer, bool> matches)
    {
        return LayerValidationHelpers.SelectMatchingCollectionPublication(
            snapshot.Graph.Publications,
            matches,
            publication =>
            {
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidateService))
                {
                    return false;
                }

                var resource = snapshot.ResolveResource(publication);
                return snapshot.IsRoutable(publication) &&
                    TenantScopeHelpers.IsPublicationVisible(context, publication, resource, candidateService);
            },
            publication => !requireProtocol ||
                (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidateService) &&
                 MetadataV2ServiceProtocols.IsProtocolEnabled(candidateService, publication, OgcApiTilesProtocol)),
            publication => MetadataV2ServiceProtocols.IsPreferredPublicationType(
                OgcApiTilesProtocol,
                publication.PublicationType));
    }

    private static bool MatchesCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string collectionId)
    {
        if (string.Equals(publication.ServiceLocalId, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Path, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Title, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var resource = snapshot.ResolveResource(publication);
        return resource is not null &&
            (string.Equals(resource.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(resource.Metadata.Title, collectionId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(resource.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase));
    }

    private static TileRequestLayer? CreateTileRequestLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Service service,
        MetadataV2Object resource)
    {
        var storageLayerId = snapshot.ResolveStorageLayerId(publication) ?? snapshot.ResolveStorageLayerId(resource);
        if (!storageLayerId.HasValue)
        {
            return null;
        }

        var publicLayerId = publication.LayerIndex ?? storageLayerId.Value;
        var collectionId = ResolveCollectionId(snapshot, publication, resource);
        var displayName = DescriptiveMetadataResolver.DatasetTitle(resource, publication);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = $"Layer {publicLayerId}";
        }

        return new TileRequestLayer(
            collectionId,
            publicLayerId,
            storageLayerId.Value,
            displayName,
            DescriptiveMetadataResolver.DatasetDescription(resource, publication),
            resource,
            publication,
            service,
            snapshot);
    }

    private static async Task<TileFeatureReaderResolution> ResolveFeatureReaderAsync(
        TileRequestLayer layer,
        IFeatureReader fallbackReader,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
        => await new TileFeatureProviderResolver(providerQueryRouter).ResolveFeatureReaderWithStorageAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            fallbackReader,
            layer.SpatialReferenceSrid,
            cancellationToken).ConfigureAwait(false);

    private static async Task<bool> SupportsVectorTilesAsync(
        TileRequestLayer layer,
        HttpContext context,
        CancellationToken cancellationToken)
        => await new TileFeatureProviderResolver(
            context.RequestServices.GetService<FeatureProviderQueryRouter>()).SupportsVectorTilesAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            cancellationToken).ConfigureAwait(false);

    private static async Task<(ITileProvider? Provider, IResult? Error)> ResolveTileProviderAsync(
        HttpContext context,
        TileRequestLayer layer,
        ITileProvider fallbackProvider,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var resolution = await new TileFeatureProviderResolver(providerQueryRouter).ResolveTileProviderAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            fallbackProvider,
            cancellationToken).ConfigureAwait(false);

        if (resolution.Provider is not null)
        {
            return (resolution.Provider, null);
        }

        return (null, StandardErrorHelpers.CreateNotImplemented(
            context,
            $"Collection '{layer.CollectionId}' is backed by data provider '{resolution.UnsupportedProviderName}', " +
            "which does not support vector tile generation."));
    }

    private static string ResolveCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
    {
        var collectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource);
        return string.IsNullOrWhiteSpace(collectionId) ? resource.Metadata.Id : collectionId;
    }

    private static string BuildDatasetTitleBase(TileRequestLayer[] layers)
    {
        if (layers.Length == 1)
        {
            return layers[0].DisplayName;
        }

        return "Dataset";
    }

    private static string BuildCollectionsQuerySuffix(string? requestedCollections, TileRequestLayer[] layers)
    {
        if (string.IsNullOrWhiteSpace(requestedCollections))
        {
            return string.Empty;
        }

        var canonicalCollections = string.Join(
            ",",
            layers.Select(layer => Uri.EscapeDataString(layer.CollectionId)));
        return $"?collections={canonicalCollections}";
    }

    // Over the PNG composite cap an unfiltered template would always fail, so it names the first
    // maxCollections distinct ids that survive the comma-split collections parser.
    internal static string BuildDatasetTileQuerySuffix(
        string? requestedCollections,
        IReadOnlyList<string> orderedCollectionIds,
        int maxCollections)
    {
        var unfiltered = string.IsNullOrWhiteSpace(requestedCollections);
        if (orderedCollectionIds.Count == 0 || (unfiltered && orderedCollectionIds.Count <= maxCollections))
        {
            return string.Empty;
        }

        var advertised = unfiltered
            ? orderedCollectionIds
                .Where(id => !id.Contains(',', StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(maxCollections)
            : orderedCollectionIds;
        return $"?collections={string.Join(",", advertised.Select(Uri.EscapeDataString))}";
    }

    internal static string DescribeDatasetTiles(string? requestedCollections, int collectionCount, int maxCollections)
        => string.IsNullOrWhiteSpace(requestedCollections) && collectionCount > maxCollections
            ? $"Dataset tiles across {collectionCount} collections. The tile template covers the first {maxCollections}; use the collections parameter to choose up to {maxCollections}."
            : $"Dataset tiles across {collectionCount} collections.";

    private static string? ExtractCollectionId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        const string marker = "/collections/";
        var index = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            trimmed = trimmed[(index + marker.Length)..];
        }

        trimmed = trimmed.TrimEnd('/');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static bool HasEmptyCommaSeparatedToken(string value)
        => value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);

    private static IResult? ValidateTileQueryParameters(
        HttpContext context,
        TileRequestLayer[] layers,
        string? datetime,
        string? subset,
        string? crs,
        string? subsetCrs,
        TileMatrixSetEntry tileMatrixSetEntry,
        out IReadOnlyDictionary<int, TemporalFilter?> temporalFilters,
        out IReadOnlyDictionary<int, VerticalSelection?> verticalSelections)
    {
        var parsedTemporalFilters = new Dictionary<int, TemporalFilter?>(layers.Length);
        temporalFilters = parsedTemporalFilters;
        var parsedVerticalSelections = new Dictionary<int, VerticalSelection?>(layers.Length);
        verticalSelections = parsedVerticalSelections;

        // A `subset` value is now accepted only when it selects the vertical (elevation)
        // axis — `subset=Z(...)` / `subset=elevation(...)`. Any other axis (or a malformed
        // vertical value) must STILL return 400: this preserves the CITE Tiles 16/16
        // "unknown subset axis is rejected" assertion. The accepted vertical selection is
        // recorded per-layer (parallel to the temporal filters) but is not yet applied to
        // the render — see the documented divergence at the raster/vector dispatch below.
        VerticalSelection? requestedVerticalSelection = null;
        if (!string.IsNullOrWhiteSpace(subset))
        {
            var isVertical = OgcVerticalSelectionParser.TryParseTilesSubset(
                subset,
                out requestedVerticalSelection,
                out var isVerticalAxis,
                out var subsetError);
            if (!isVerticalAxis)
            {
                // Unknown / non-vertical axis (e.g. E(0:1)): unchanged blanket reject.
                return StandardErrorHelpers.CreateBadRequest(context, "The subset parameter is not supported.");
            }

            if (!isVertical)
            {
                // Vertical axis but malformed / out-of-form value: reject with the parser detail.
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    subsetError ?? "Invalid vertical subset value.");
            }
        }

        if (!IsSupportedCrs(crs, tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Unsupported crs '{crs}'. Only the CRS matching the tile matrix set is supported.");
        }

        if (!IsSupportedCrs(subsetCrs, tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Unsupported subset-crs '{subsetCrs}'. Only the CRS matching the tile matrix set is supported.");
        }

        var entitlementChecked = false;
        foreach (var layer in layers)
        {
            if (!OgcTemporalFilterParser.TryParse(datetime, layer.Resource, out var temporalFilter, out var errorMessage))
            {
                var detail = layers.Length > 1
                    ? $"Collection '{layer.CollectionId}' cannot satisfy the requested datetime filter. {errorMessage ?? "Invalid datetime parameter."}"
                    : errorMessage ?? "Invalid datetime parameter.";
                return StandardErrorHelpers.CreateBadRequest(context, detail);
            }

            // Time-filtered tiles are a Pro capability. Mirror the GeoServices
            // FeatureServer tile gate (temporal.time-series-tiles), enforced
            // only when the datetime parameter produces an actual filter.
            if (temporalFilter is not null && !entitlementChecked)
            {
                var entitlementError = LicenseGate.RequireEntitlement(
                    context,
                    "temporal.time-series-tiles",
                    "Time-filtered vector tiles");
                if (entitlementError is not null)
                {
                    return entitlementError;
                }

                entitlementChecked = true;
            }

            parsedTemporalFilters[layer.StorageLayerId] = temporalFilter;

            // Record the requested vertical selection for every layer in the request,
            // parallel to the temporal filter. Recorded only — no per-layer elevation
            // validation against advertised values exists yet (the datacube vertical
            // extent is deferred).
            parsedVerticalSelections[layer.StorageLayerId] = requestedVerticalSelection;
        }

        return null;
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

    private static TemporalFilter? GetTemporalFilterForLayer(
        TileRequestLayer layer,
        IReadOnlyDictionary<int, TemporalFilter?> temporalFilters)
        => temporalFilters.TryGetValue(layer.StorageLayerId, out var temporalFilter) ? temporalFilter : null;

    private static VerticalSelection? GetVerticalSelectionForLayer(
        TileRequestLayer layer,
        IReadOnlyDictionary<int, VerticalSelection?> verticalSelections)
        => verticalSelections.TryGetValue(layer.StorageLayerId, out var verticalSelection) ? verticalSelection : null;

    private static bool IsSupportedCrs(string? crs, TileMatrixSetEntry tileMatrixSetEntry)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return true;
        }

        var trimmed = crs.Trim();
        var normalized = OgcFeaturesUtilities.NormalizeCrsUri(trimmed);

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg))
        {
            normalized = $"http://www.opengis.net/def/crs/EPSG/0/{epsg}";
        }

        // Built-in gridsets keep their exact accepted-CRS sets so the CITE Tiles assertions and
        // existing snapshot guards stay byte-identical.
        if (tileMatrixSetEntry.IsBuiltIn)
        {
            if (OgcTilesUtilities.IsWorldCrs84Quad(tileMatrixSetEntry.Id))
            {
                return string.Equals(normalized, OgcTilesUtilities.Crs84, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(normalized, "http://www.opengis.net/def/crs/EPSG/0/4326", StringComparison.OrdinalIgnoreCase)
                       || string.Equals(normalized, "http://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(normalized, OgcTilesUtilities.WebMercatorCrs, StringComparison.OrdinalIgnoreCase);
        }

        // Custom gridset: tiles are delivered in the gridset CRS, so accept the gridset's
        // own CRS URI or the equivalent EPSG code form.
        if (string.Equals(normalized, tileMatrixSetEntry.Crs, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(
            normalized,
            $"http://www.opengis.net/def/crs/EPSG/0/{tileMatrixSetEntry.Srid}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static IResult CreateFormatError(HttpContext context, string? formatParameter)
    {
        if (string.IsNullOrWhiteSpace(formatParameter))
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested format is not acceptable.");
        }

        var normalized = formatParameter.Trim().ToLowerInvariant();
        var detail = normalized switch
        {
            "geojson" => "GeoJSON format is only supported for feature content.",
            "gml" => "GML format is only supported for feature content.",
            "xml" => "GML format is only supported for feature content.",
            _ => $"Unsupported format '{formatParameter}'."
        };

        return StandardErrorHelpers.CreateBadRequest(context, detail);
    }

    private static bool TryRequireTenantContext(HttpContext context, out IResult? error)
    {
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        if (tenantContext is not null && tenantContext.RequireTenantId(out var tenantId, out _))
        {
            Activity.Current?.SetTag("honua.tenant_id", tenantId);
            error = null;
            return true;
        }

        error = StandardErrorHelpers.CreateForbidden(
            context,
            "Tenant context is required to access tiles.");
        return false;
    }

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

    private readonly record struct TileRequestLayerResolution(TileRequestLayer? Layer, IResult? Error);

    internal readonly record struct RasterQueryProjection(
        TileBounds QueryBounds,
        int QuerySrid,
        int OutputSrid,
        int? RenderSourceSrid,
        int? RenderTargetSrid,
        bool UsesProviderTransform);

}
