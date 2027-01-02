// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct MapRenderTables(string RasterData, RasterBlockSql Blocks);

internal readonly record struct MapClipPlan(RasterBlockSql Blocks, int? BboxSrid, int? EffectiveOutputSrid);

internal readonly record struct MapRenderSql(
    string CommandText,
    IReadOnlyList<(string Name, object Value)> Parameters,
    int? EffectiveOutputSrid);

internal static class PostgresRasterMapSqlBuilder
{
    private readonly record struct RasterSelection(string BboxCte, string RasterExpr)
    {
        public string BboxColumn => BboxCte.Length == 0 ? string.Empty : ", bbox";

        public string BboxJoin => BboxCte.Length == 0
            ? string.Empty
            : "INNER JOIN bbox_per_srid ON raster_srid = srid AND ST_Intersects(convex_hull, bbox)";
    }

    private const string SourceNoDataBands = "(SELECT bands FROM source_nodata)";

    private static readonly FrozenSet<string> _allowedOutputFormats =
        new[] { "GTiff", "PNG", "JPEG" }.ToFrozenSet(StringComparer.Ordinal);

    internal static MapRenderSql BuildRenderSql(MapRenderTables tables, int[] layerIds, MapRenderRequest request)
        => BuildRenderSql(tables, layerIds, (request, MapDisplayStretch.Unknown));

    internal static MapRenderSql BuildRenderSql(
        MapRenderTables tables,
        int[] layerIds,
        (MapRenderRequest Request, MapDisplayStretch DisplayStretch) render)
    {
        var (request, displayStretch) = render;
        var formatName = request.Format.ToGdalDriverName();
        if (!_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }

        var hasBbox = request.BoundingBox is { Length: 4 };
        var bboxSrid = request.BoundingBoxCrs ?? request.Crs;
        var effectiveOutputSrid = layerIds.Length > 1 ? request.Crs ?? bboxSrid : request.Crs;
        var parameters = new List<(string Name, object Value)>
        {
            ("@layerIds", layerIds),
            ("@width", request.Width),
            ("@height", request.Height)
        };

        var selection = BuildRasterSelection(
            new MapClipPlan(tables.Blocks, bboxSrid, effectiveOutputSrid), request, parameters);
        var timeAndWindowCtes = BuildTimeAndWindowCtes(request, selection, parameters);
        var outputCtes = hasBbox
            ? BuildFramedOutputCtes(bboxSrid, effectiveOutputSrid)
            : layerIds.Length > 1
                ? BuildMultiLayerUnframedOutputCtes()
                : BuildSingleLayerUnframedOutputCtes();
        var gdalOptionsExpr = AppendGdalOptionParameters(formatName, request, parameters);
        var sql = FormatRenderSql(tables.RasterData, ($"{timeAndWindowCtes},\n{BuildSourceNoDataCte(tables.Blocks)}", outputCtes), (formatName, gdalOptionsExpr, displayStretch));

        return new MapRenderSql(sql, parameters, effectiveOutputSrid);
    }

    private static string FormatRenderSql(
        string rasterDataTable,
        (string TimeAndWindowCtes, string OutputCtes) ctes,
        (string FormatName, string GdalOptionsExpr, MapDisplayStretch DisplayStretch) encoding)
        => $$"""
            WITH requested_layers AS (
                SELECT layer_id, MIN(layer_order) AS layer_order
                FROM unnest(@layerIds) WITH ORDINALITY AS u(layer_id, layer_order)
                GROUP BY layer_id
            ),
            source AS (
                SELECT r.id,
                       r.layer_id,
                       r.srid,
                       r.scale_x,
                       r.scale_y,
                       r.skew_x,
                       r.skew_y,
                       r.convex_hull,
                       r.created_at,
                       r.second_band_is_alpha,
                       r.fourth_band_is_alpha,
                       COALESCE(r.acquisition_date, r.created_at) AS effective_acquisition,
                       rl.layer_order
                FROM {{rasterDataTable}} r
                INNER JOIN requested_layers rl ON rl.layer_id = r.layer_id
            ),
            {{ctes.TimeAndWindowCtes}},
            {{ctes.OutputCtes}}
            SELECT ST_AsGDALRaster({{FormatEncodedRasterExpression(encoding.FormatName, encoding.DisplayStretch)}}, '{{encoding.FormatName}}', {{encoding.GdalOptionsExpr}}) AS data,
                   ST_SRID(rast) AS srid,
                   ST_XMin(ST_Envelope(rast)) AS xmin,
                   ST_YMin(ST_Envelope(rast)) AS ymin,
                   ST_XMax(ST_Envelope(rast)) AS xmax,
                   ST_YMax(ST_Envelope(rast)) AS ymax
            FROM resized
            WHERE rast IS NOT NULL
            """;

    private static string FormatEncodedRasterExpression(string formatName, MapDisplayStretch displayStretch)
    {
        if (formatName is not ("PNG" or "JPEG"))
        {
            return "rast";
        }

        var format = formatName == "PNG" ? RasterFormat.PNG : RasterFormat.JPEG;
        var alpha = format == RasterFormat.PNG ? RecordedAlphaSql.For("filtered", "TRUE") : RecordedAlphaSql.None;
        var selected = PostgresRasterStore.SelectDisplayBands("rast", alpha);
        return displayStretch.Mode switch
        {
            MapDisplayStretchMode.Stretched => PostgresRasterStore.BuildStretchedDisplayExpression(
                selected, PostgresRasterStore.CapDisplayStretchBounds(displayStretch.Bounds, format)!,
                new PostgresRasterStore.StretchedDisplayOptions
                {
                    Format = format,
                    SourceNoDataBands = SourceNoDataBands,
                    HasFramePadding = true
                }),
            MapDisplayStretchMode.ByteRange => FormatByBandCount(
                selected, colorBands => PostgresRasterStore.BuildByteDisplayExpression("map_display.rast", colorBands, format)),
            _ when format == RasterFormat.PNG => FormatByBandCount(
                selected, colorBands => PostgresRasterStore.BuildSignedNoDataDisplayExpression("map_display.rast", colorBands)),
            _ => selected
        };
    }

    // Clipping and merging give every band a NoData value, so the bands that declared one are read from the stored blocks.
    private static string BuildSourceNoDataCte(RasterBlockSql blocks)
        => $"""
            source_nodata AS (
                SELECT {PostgresRasterStore.SourceNoDataBandsSql} AS bands
                FROM (SELECT {blocks.Coarsest("filtered")} AS rast FROM filtered) layouts
            )
            """;

    private static string FormatByBandCount(string raster, Func<int, string> formatColorBands)
        => $"(WITH map_display AS MATERIALIZED (SELECT {raster} AS rast) "
            + "SELECT CASE WHEN ST_NumBands(map_display.rast) IN (1, 2) "
            + $"THEN {formatColorBands(1)} "
            + $"ELSE {formatColorBands(DefaultDisplayStretch.ColorBands)} "
            + "END FROM map_display)";

    // The window CTEs read the rows of `filtered`: each raster's header and the blocks it needs.
    private static RasterSelection BuildRasterSelection(
        MapClipPlan spatial,
        MapRenderRequest request,
        List<(string Name, object Value)> parameters)
    {
        var selection = new RasterSelection(string.Empty, spatial.Blocks.All("filtered"));
        var hasBbox = request.BoundingBox is { Length: 4 };

        if (hasBbox)
        {
            var expandedBboxExpr = ExpandedByOneCell("filtered.bbox", "filtered");
            selection = new RasterSelection(
                BuildBboxPerSridCte(spatial.BboxSrid),
                $"ST_Clip({spatial.Blocks.NativeWindow("filtered", expandedBboxExpr)}, {expandedBboxExpr})");
            AppendBboxParameters(request.BoundingBox, spatial.BboxSrid, parameters);
        }

        if (spatial.EffectiveOutputSrid is > 0)
        {
            if (!hasBbox)
            {
                selection = selection with { RasterExpr = RasterProjectionSql.TransformIfNeeded(selection.RasterExpr, "@outputSrid") };
            }

            parameters.Add(("@outputSrid", spatial.EffectiveOutputSrid.Value));
        }

        return selection;
    }

    private static string BuildBboxPerSridCte(int? bboxSrid)
        => $"""
            bbox_per_srid AS MATERIALIZED (
                SELECT raster_srid, {BboxGeometry(bboxSrid, "raster_srid")} AS bbox
                FROM (SELECT DISTINCT srid AS raster_srid FROM source) srids
            ),
            """;

    private static string BboxGeometry(int? bboxSrid, string sridExpr)
        => bboxSrid is > 0 ? RasterMapBboxSql.TransformedTo(sridExpr, bboxSrid.Value) : RasterMapBboxSql.In(sridExpr);

    // Edge cells only partly inside the bbox still reach the frame.
    private static string ExpandedByOneCell(string geometry, string alias)
        => $"ST_Expand({geometry}, abs({alias}.scale_x) + abs({alias}.skew_x), abs({alias}.scale_y) + abs({alias}.skew_y))";

    private static void AppendBboxParameters(
        double[] bbox,
        int? bboxSrid,
        List<(string Name, object Value)> parameters)
    {
        if (bboxSrid is > 0)
        {
            parameters.Add(("@bboxSrid", bboxSrid.Value));
        }

        parameters.Add(("@bboxMinX", bbox[0]));
        parameters.Add(("@bboxMinY", bbox[1]));
        parameters.Add(("@bboxMaxX", bbox[2]));
        parameters.Add(("@bboxMaxY", bbox[3]));
    }

    private static string BuildTimeAndWindowCtes(
        MapRenderRequest request,
        RasterSelection selection,
        List<(string Name, object Value)> parameters)
        => !request.DateTime.HasValue && !request.DateTimeFrom.HasValue
            ? BuildUnfilteredWindowCtes(selection)
            : BuildTemporalWindowCtes(request, selection, parameters);

    private static string BuildUnfilteredWindowCtes(RasterSelection selection)
        => BuildFilteredAndWindowedCtes("TRUE", selection);

    private static string BuildFilteredAndWindowedCtes(
        string sourcePredicate,
        RasterSelection selection)
        => $$"""
            {{selection.BboxCte}}
            filtered AS MATERIALIZED (
                SELECT id, srid, scale_x, scale_y, skew_x, skew_y, effective_acquisition, created_at, layer_order,
                       second_band_is_alpha, fourth_band_is_alpha{{selection.BboxColumn}}
                FROM source
                {{selection.BboxJoin}}
                WHERE {{sourcePredicate}}
            ),
            windowed AS (
                SELECT {{selection.RasterExpr}} AS rast, effective_acquisition, created_at, id, layer_order
                FROM filtered
            )
            """;

    private static string BuildTemporalWindowCtes(
        MapRenderRequest request,
        RasterSelection selection,
        List<(string Name, object Value)> parameters)
    {
        var hasUpper = request.DateTime.HasValue;
        var hasLower = request.DateTimeFrom.HasValue;
        var rangePredicate = (hasUpper, hasLower) switch
        {
            (true, true) => "effective_acquisition >= @timestampFrom AND effective_acquisition <= @timestampTo",
            (true, false) => "effective_acquisition <= @timestampTo",
            _ => "effective_acquisition >= @timestampFrom"
        };
        if (hasUpper)
        {
            parameters.Add(("@timestampTo", request.DateTime!.Value.UtcDateTime));
        }

        if (hasLower)
        {
            parameters.Add(("@timestampFrom", request.DateTimeFrom!.Value.UtcDateTime));
        }

        return $"""
            selected_time AS (
                SELECT layer_id, MAX(effective_acquisition) AS target_acquisition
                FROM source
                WHERE {rangePredicate}
                GROUP BY layer_id
            ),
            {BuildFilteredAndWindowedCtes(
                "EXISTS (SELECT 1 FROM selected_time st WHERE st.layer_id = source.layer_id AND source.effective_acquisition = st.target_acquisition)",
                selection)}
            """;
    }

    // Frames the clipped/unioned raster onto a @width x @height canvas spanning the full
    // requested bbox so partial overlaps stay geospatially registered instead of stretching.
    private static string BuildFramedOutputCtes(int? bboxSrid, int? effectiveOutputSrid)
        => $"{BuildFrameGridCtes(bboxSrid, effectiveOutputSrid)},\n{BuildWarpedAndFramedCtes()}";

    private static string BuildFrameGridCtes(int? bboxSrid, int? effectiveOutputSrid)
    {
        var (frameBoundsGeomExpr, targetSridExpr) = BuildFrameBoundsExpression(bboxSrid, effectiveOutputSrid);
        return $"""
            frame_sample AS (
                SELECT rast
                FROM windowed
                WHERE rast IS NOT NULL AND NOT ST_IsEmpty(rast)
                ORDER BY layer_order ASC, effective_acquisition ASC, created_at ASC, id ASC
                LIMIT 1
            ),
            frame_bounds AS (
                SELECT {frameBoundsGeomExpr} AS geom,
                       {targetSridExpr} AS srid
                FROM frame_sample
            ),
            frame_grid AS (
                SELECT ST_MakeEmptyRaster(
                    @width, @height,
                    ST_XMin(fb.geom), ST_YMax(fb.geom),
                    (ST_XMax(fb.geom) - ST_XMin(fb.geom)) / @width::double precision,
                    -((ST_YMax(fb.geom) - ST_YMin(fb.geom)) / @height::double precision),
                    0.0, 0.0, fb.srid) AS rast
                FROM frame_bounds fb
            )
            """;
    }

    private static string BuildWarpedAndFramedCtes()
        => $"""
            warped AS (
                SELECT CASE WHEN ST_SRID(w.rast) = ST_SRID(g.rast)
                            THEN ST_Resample(w.rast, g.rast, 'NearestNeighbor')
                            ELSE ST_Transform(w.rast, g.rast, 'NearestNeighbor')
                       END AS rast,
                       w.layer_order,
                       w.effective_acquisition,
                       w.created_at,
                       w.id
                FROM windowed w
                CROSS JOIN frame_grid g
                WHERE w.rast IS NOT NULL AND NOT ST_IsEmpty(w.rast)
            ),
            merged AS (
                SELECT ST_Union(rast, 'LAST' ORDER BY layer_order ASC, effective_acquisition ASC, created_at ASC, id ASC) AS rast
                FROM warped
                WHERE rast IS NOT NULL AND NOT ST_IsEmpty(rast)
            ),
            resized AS (
                SELECT {RasterGridFrameSql.FrameAlignedRaster("m.rast", "g.rast")} AS rast
                FROM merged m
                CROSS JOIN frame_grid g
                WHERE m.rast IS NOT NULL AND NOT ST_IsEmpty(m.rast)
            )
            """;

    private static (string BoundsGeomExpr, string TargetSridExpr) BuildFrameBoundsExpression(
        int? bboxSrid,
        int? effectiveOutputSrid)
    {
        const string RasterSrid = "ST_SRID(frame_sample.rast)";
        var targetSridExpr = effectiveOutputSrid is > 0 ? "@outputSrid" : RasterSrid;
        return bboxSrid is > 0
            ? (RasterMapBboxSql.TransformedTo(targetSridExpr, bboxSrid.Value), targetSridExpr)
            : ($"ST_Envelope(ST_Transform({RasterMapBboxSql.In(RasterSrid)}, {targetSridExpr}))", targetSridExpr);
    }

    private static string BuildSingleLayerUnframedOutputCtes()
        => BuildMergedAndResizedUnframedCtes("windowed");

    private static string BuildMultiLayerUnframedOutputCtes()
        => $"""
            reference_raster AS (
                SELECT rast
                FROM windowed
                WHERE rast IS NOT NULL AND NOT ST_IsEmpty(rast)
                ORDER BY layer_order ASC, effective_acquisition ASC, created_at ASC, id ASC
                LIMIT 1
            ),
            aligned AS (
                SELECT ST_Resample(windowed.rast, reference_raster.rast, 'Bilinear') AS rast,
                       windowed.layer_order,
                       windowed.effective_acquisition,
                       windowed.created_at,
                       windowed.id
                FROM windowed
                CROSS JOIN reference_raster
                WHERE windowed.rast IS NOT NULL AND NOT ST_IsEmpty(windowed.rast)
            ),
            {BuildMergedAndResizedUnframedCtes("aligned")}
            """;

    private static string BuildMergedAndResizedUnframedCtes(string unionSource)
        => $"""
            merged AS (
                SELECT ST_Union(rast, 'LAST' ORDER BY layer_order ASC, effective_acquisition ASC, created_at ASC, id ASC) AS rast
                FROM {unionSource}
                WHERE rast IS NOT NULL AND NOT ST_IsEmpty(rast)
            ),
            resized AS (
                SELECT {RasterProjectionSql.ResizePreservingGrid("rast", "@width", "@height")} AS rast
                FROM merged
                WHERE rast IS NOT NULL
            )
            """;

    private static string AppendGdalOptionParameters(
        string formatName,
        MapRenderRequest request,
        List<(string Name, object Value)> parameters)
    {
        var gdalOptions = PostgresRasterMapRenderer.BuildGdalCreationOptions(formatName, request);
        if (gdalOptions.Length == 0)
        {
            return "NULL";
        }

        for (var g = 0; g < gdalOptions.Length; g++)
        {
            parameters.Add(($"@gdalOpt{g}", gdalOptions[g]));
        }

        var arrayExpr = $"ARRAY[{string.Join(", ", gdalOptions.Select((_, i) => $"@gdalOpt{i}"))}]";
        return gdalOptions.Contains("COMPRESS=JPEG", StringComparer.Ordinal)
            ? PostgresRasterStore.GuardJpegTiffOptions(arrayExpr)
            : arrayExpr;
    }
}
