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
                    tileMatrixSetEntry.Id)
                {
                    TileSize = new SKSizeI(gridGeometry.TileWidth, gridGeometry.TileHeight)
                };

                if (layers.Length == 1 && GetVerticalSelectionForLayer(layer, verticalSelections) is { } verticalSelection)
                {
                    activity?.SetTag("honua.tile.vertical_selection", verticalSelection.RawValue);
                }

                return await HandleRasterTileAsync(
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
                    TileLayerSource.For(layer.Snapshot, layer.Publication, layer.Resource),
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
}
