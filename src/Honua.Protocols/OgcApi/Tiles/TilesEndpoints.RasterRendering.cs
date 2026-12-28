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
    private static async Task<IResult> HandleRasterTileAsync(
        HttpContext context,
        TileRequestLayer[] layers,
        RasterTileRenderContext renderContext,
        IReadOnlyDictionary<int, TemporalFilter?> temporalFilters,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var (renderLease, renderError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireCombinedRenderLeaseAsync(
                context,
                ("ogc-tiles.raster-tile", renderContext.TileSize.Width, renderContext.TileSize.Height),
                (null, cancellationToken))
            .ConfigureAwait(false);
        if (renderError is not null)
        {
            return renderError;
        }

        await using var renderScope = renderLease;

        var activity = renderContext.Activity;
        var tileset = new TilesetAddress("OgcApiTiles", layers[0].CollectionId, renderContext.TileMatrixSetId);
        SharedCacheResponse.UseTileset(context, renderContext.TileOptions, tileset);

        var tileCanvas = await TileRenderer.CreateCanvasAsync(
            context, (renderContext.Bounds, renderContext.FilterSrid, renderContext.TileSize), cancellationToken).ConfigureAwait(false);
        using var renderer = new TileRenderer(tileCanvas);
        foreach (var layer in layers)
        {
            var layerDraw = new RasterTileLayerDraw
            {
                Renderer = renderer,
                RenderContext = renderContext,
                Layer = layer,
                TemporalFilter = GetTemporalFilterForLayer(layer, temporalFilters)
            };
            if (await DrawRasterTileLayerAsync(context, layerDraw, providerQueryRouter, cancellationToken).ConfigureAwait(false) is { } error)
            {
                return error;
            }
        }

        if (renderer.FeatureCount == 0)
        {
            return EmptyRasterTile(activity);
        }

        var imageBytes = renderer.EncodePng();

        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, renderer.FeatureCount);
        activity?.SetTag("honua.tile.bytes", imageBytes.Length);
        activity?.SetTag("honua.tile.format", "png");

        return Results.Bytes(imageBytes, MediaTypes.Png);
    }

    // The per-tile feature limit is a page size here: an image has no way to say that features were left out.
    private static async Task<IResult?> DrawRasterTileLayerAsync(
        HttpContext context,
        RasterTileLayerDraw layerDraw,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var (renderer, renderContext, layer, temporalFilter) = (layerDraw.Renderer, layerDraw.RenderContext, layerDraw.Layer, layerDraw.TemporalFilter);
        var stylePlan = await ResolveTileStylePlanAsync(context, layer, cancellationToken).ConfigureAwait(false);
        if (!StyleTranslator.IsAnyLayerInZoomRange(stylePlan.StyleLayers, renderer.Zoom))
        {
            return null;
        }

        // Routed per layer: a dataset tile can mix primary- and secondary-provider-backed collections.
        var usesRoutedReader = TileFeatureProviderResolver.RequiresRouting(layer.Snapshot, layer.Publication);
        var readerResolution = await ResolveFeatureReaderAsync(
            layer,
            context.RequestServices.GetRequiredService<IFeatureReader>(),
            providerQueryRouter,
            cancellationToken).ConfigureAwait(false);
        var filterSrid = renderContext.FilterSrid;
        var sourceSrid = usesRoutedReader
            ? readerResolution.StorageSrid ?? layer.SpatialReferenceSrid
            : filterSrid;
        var projection = CreateRasterQueryProjection(
            TileRenderer.BufferForQuery(renderContext.Bounds, filterSrid, renderContext.TileSize), filterSrid, sourceSrid, usesRoutedReader);
        var idField = layer.Resource.FindPrimaryIdField();
        var source = new LayerFeatureSource
        {
            Reader = readerResolution.Reader,
            LayerId = layer.StorageLayerId,
            Publication = layer.Publication,
            Query = RasterMapRenderingPipeline.CreateRasterFeatureQuery(
                stylePlan,
                CreateBboxSpatialFilter(projection.QueryBounds, projection.QuerySrid),
                usesRoutedReader ? sourceSrid : layer.SpatialReferenceSrid,
                projection.OutputSrid,
                renderContext.TileLimits.MaxFeaturesPerTile,
                temporalFilter: temporalFilter,
                stableOrderField: idField?.Name,
                stableOrderFieldType: idField?.Type)
        };

        try
        {
            await foreach (var features in RasterMapRenderingPipeline
                .ReadDrawBatchesAsync(source, stylePlan.StyleLayers, cancellationToken).ConfigureAwait(false))
            {
                renderer.Draw(new TileRenderer.TileRenderLayer(features, layer.GeometryType, stylePlan.StyleLayers)
                {
                    SourceSrid = projection.RenderSourceSrid,
                    TargetSrid = projection.RenderTargetSrid
                });
            }
        }
        catch (NotSupportedException) when (projection.UsesProviderTransform)
        {
            return CreateUnsupportedRasterCrsResult(context, layer.CollectionId, sourceSrid, filterSrid);
        }

        return null;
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
            // GeometryWkbWriter is not documented as thread-safe; construct per call like
            // the other writer call sites in this slice (antimeridian path only).
            return SpatialFilter.Create(new GeometryWkbWriter().Write(multiPolygon), SpatialRelationship.Intersects, srid);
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
}
