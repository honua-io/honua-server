// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct MapRenderTables(string RasterData, RasterBlockSql Blocks);

internal readonly record struct MapClipPlan(RasterBlockSql Blocks, int? BboxSrid, int? EffectiveOutputSrid);

internal readonly record struct MapRenderSql(
    string CommandText,
    IReadOnlyList<(string Name, object Value)> Parameters,
    int? EffectiveOutputSrid);

internal static class PostgresRasterMapSqlBuilder
{
    private static readonly FrozenSet<string> _allowedOutputFormats =
        new[] { "GTiff", "PNG", "JPEG" }.ToFrozenSet(StringComparer.Ordinal);

    internal static MapRenderSql BuildRenderSql(
        MapRenderTables tables,
        int[] layerIds,
        MapRenderRequest request)
        => BuildRenderSql(tables, layerIds, (request, null));

    internal static MapRenderSql BuildRenderSql(
        MapRenderTables tables,
        int[] layerIds,
        (MapRenderRequest Request, IReadOnlyList<StretchBounds>? StretchBounds) render)
    {
        var (request, stretchBounds) = render;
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

        var filter = BuildClipAndProjectionExpressions(
            new MapClipPlan(tables.Blocks, bboxSrid, effectiveOutputSrid), request, parameters);
        var timeAndWindowCtes = BuildTimeAndWindowCtes(request, filter, parameters);
        var outputCtes = hasBbox
            ? BuildFramedOutputCtes(bboxSrid, effectiveOutputSrid)
            : layerIds.Length > 1
                ? BuildMultiLayerUnframedOutputCtes()
                : BuildSingleLayerUnframedOutputCtes();
        var gdalOptionsExpr = AppendGdalOptionParameters(formatName, request, parameters);
        var sql = FormatRenderSql(tables.RasterData, (timeAndWindowCtes, outputCtes), (formatName, gdalOptionsExpr, stretchBounds));

        return new MapRenderSql(sql, parameters, effectiveOutputSrid);
    }

    private static string FormatRenderSql(
        string rasterDataTable,
        (string TimeAndWindowCtes, string OutputCtes) ctes,
        (string FormatName, string GdalOptionsExpr, IReadOnlyList<StretchBounds>? StretchBounds) encoding)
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
                       r.fourth_band_is_alpha,
                       COALESCE(r.acquisition_date, r.created_at) AS effective_acquisition,
                       rl.layer_order
                FROM {{rasterDataTable}} r
                INNER JOIN requested_layers rl ON rl.layer_id = r.layer_id
            ),
            {{ctes.TimeAndWindowCtes}},
            {{ctes.OutputCtes}}
            SELECT ST_AsGDALRaster({{FormatEncodedRasterExpression(encoding.FormatName, encoding.StretchBounds)}}, '{{encoding.FormatName}}', {{encoding.GdalOptionsExpr}}) AS data,
                   ST_SRID(rast) AS srid,
                   ST_XMin(ST_Envelope(rast)) AS xmin,
                   ST_YMin(ST_Envelope(rast)) AS ymin,
                   ST_XMax(ST_Envelope(rast)) AS xmax,
                   ST_YMax(ST_Envelope(rast)) AS ymax
            FROM resized
            WHERE rast IS NOT NULL
            """;

    private static string FormatEncodedRasterExpression(string formatName, IReadOnlyList<StretchBounds>? stretchBounds)
    {
        var selected = formatName switch
        {
            "PNG" => PostgresRasterStore.SelectDisplayBands("rast", RecordedAlphaSql.For("filtered", "TRUE").FourthBand),
            "JPEG" => PostgresRasterStore.SelectDisplayBands("rast", RecordedAlphaSql.None.FourthBand),
            _ => null
        };
        if (selected is null)
        {
            return "rast";
        }

        var format = formatName == "PNG" ? RasterFormat.PNG : RasterFormat.JPEG;
        return stretchBounds is { Count: > 0 }
            ? PostgresRasterStore.BuildStretchedDisplayExpression(selected, stretchBounds, format)
            : selected;
    }

    // The window CTEs read the rows of `filtered`: each raster's header and the blocks it needs.
    private static (string SelectionPredicate, string RasterExpr) BuildClipAndProjectionExpressions(
        MapClipPlan spatial,
        MapRenderRequest request,
        List<(string Name, object Value)> parameters)
    {
        var rasterExpr = spatial.Blocks.All("filtered");
        var selectionPredicate = string.Empty;
        var hasBbox = request.BoundingBox is { Length: 4 };

        if (hasBbox)
        {
            var expandedBboxExpr = ExpandedByOneCell(BboxGeometry(spatial.BboxSrid, "filtered.srid"), "filtered");
            rasterExpr = $"ST_Clip({spatial.Blocks.NativeWindow("filtered", expandedBboxExpr)}, {expandedBboxExpr})";
            selectionPredicate = $" AND ST_Intersects(convex_hull, {BboxGeometry(spatial.BboxSrid, "srid")})";
            AppendBboxParameters(request.BoundingBox, spatial.BboxSrid, parameters);
        }

        if (spatial.EffectiveOutputSrid is > 0)
        {
            if (!hasBbox)
            {
                rasterExpr = RasterProjectionSql.TransformIfNeeded(rasterExpr, "@outputSrid");
            }

            parameters.Add(("@outputSrid", spatial.EffectiveOutputSrid.Value));
        }

        return (selectionPredicate, rasterExpr);
    }

    private static string BboxGeometry(int? bboxSrid, string sridExpr)
        => bboxSrid is > 0
            ? TransformEnvelope("ST_MakeEnvelope(@bboxMinX, @bboxMinY, @bboxMaxX, @bboxMaxY, @bboxSrid)", "@bboxSrid", sridExpr)
            : $"ST_MakeEnvelope(@bboxMinX, @bboxMinY, @bboxMaxX, @bboxMaxY, {sridExpr})";

    private static string TransformEnvelope(string envelopeExpr, string sourceSridExpr, string targetSridExpr)
    {
        var mercatorSrid = RasterWebMercatorSql.TileSrid.ToString(CultureInfo.InvariantCulture);
        var geoSrids = DatumTransformSql.GeographicSridListLiteral;
        var mercatorClip = DatumTransformSql.BuildWebMercatorClipEnvelope(4326);
        var segmentize = "ST_Segmentize(clipped, GREATEST(ST_XMax(clipped) - ST_XMin(clipped), ST_YMax(clipped) - ST_YMin(clipped), 1e-9) / 64.0)";
        var sourceSegmentize = "ST_Segmentize(a.env, GREATEST(ST_XMax(a.env) - ST_XMin(a.env), ST_YMax(a.env) - ST_YMin(a.env), 1e-9) / 64.0)";
        var areaOfUseLookup = BuildAreaOfUseBoxSql("a.dst_srid", mercatorSrid, geoSrids);
        return $"""
            (SELECT CASE WHEN src_srid = dst_srid THEN env
                         WHEN ST_IsEmpty(clipped) THEN ST_SetSRID('POLYGON EMPTY'::geometry, dst_srid)
                         WHEN should_segmentize THEN ST_Envelope(ST_Transform({segmentize}, dst_srid))
                         ELSE ST_Envelope(ST_Transform(clipped, dst_srid))
                    END
             FROM (SELECT a.env, a.src_srid, a.dst_srid,
                          CASE WHEN a.dst_srid = {mercatorSrid} AND a.src_srid IN ({geoSrids})
                               THEN ST_CollectionExtract(ST_Intersection(a.env, ST_SetSRID({mercatorClip}, a.src_srid)), 3)
                               WHEN aou.box IS NOT NULL AND a.src_srid IN ({geoSrids})
                               THEN ST_CollectionExtract(ST_Intersection(a.env, ST_SetSRID(aou.box, a.src_srid)), 3)
                               WHEN aou.box IS NOT NULL
                               THEN ST_CollectionExtract(ST_Intersection(ST_Transform({sourceSegmentize}, 4326), ST_SetSRID(aou.box, 4326)), 3)
                               ELSE a.env
                          END AS clipped,
                          (a.dst_srid = {mercatorSrid} OR a.dst_srid IN ({geoSrids}) OR aou.box IS NOT NULL) AS should_segmentize
                   FROM (SELECT {envelopeExpr} AS env, {sourceSridExpr} AS src_srid, {targetSridExpr} AS dst_srid) a
                   LEFT JOIN LATERAL ({areaOfUseLookup}) aou ON true) b)
            """;
    }

    private static string BuildAreaOfUseBoxSql(string dstSridExpr, string mercatorSrid, string geoSrids)
    {
        var margin = DatumTransformSql.AreaOfUseMarginDegrees.ToString(CultureInfo.InvariantCulture);
        var polar = DatumTransformSql.PolarLatitudeLimit.ToString(CultureInfo.InvariantCulture);
        return "SELECT ST_MakeEnvelope("
            + $"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN -180 ELSE GREATEST(u.w - {margin}, -180) END, "
            + $"GREATEST(u.s - {margin}, LEAST(u.s, -{polar})), "
            + $"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN 180 ELSE LEAST(u.e + {margin}, 180) END, "
            + $"LEAST(u.n + {margin}, GREATEST(u.n, {polar}))) AS box "
            + "FROM (SELECT "
            + "(xpath('/table/row/w/text()', x.doc))[1]::text::float8 AS w, "
            + "(xpath('/table/row/s/text()', x.doc))[1]::text::float8 AS s, "
            + "(xpath('/table/row/e/text()', x.doc))[1]::text::float8 AS e, "
            + "(xpath('/table/row/n/text()', x.doc))[1]::text::float8 AS n "
            + "FROM (SELECT query_to_xml("
            + "'SELECT ST_X(p.point_sw) AS w, ST_Y(p.point_sw) AS s, ST_X(p.point_ne) AS e, ST_Y(p.point_ne) AS n "
            + "FROM spatial_ref_sys r CROSS JOIN LATERAL postgis_srs(r.auth_name::text, r.auth_srid::text) p "
            + "WHERE r.srid = ' || (" + dstSridExpr + ")::integer || ' AND r.auth_name IS NOT NULL "
            + "AND p.point_sw IS NOT NULL AND p.point_ne IS NOT NULL LIMIT 1', false, false, '') AS doc "
            + $"WHERE a.src_srid <> {dstSridExpr} AND {dstSridExpr} <> {mercatorSrid} "
            + $"AND {dstSridExpr} NOT IN ({geoSrids}) AND to_regproc('postgis_srs') IS NOT NULL) x) u "
            + "WHERE u.w IS NOT NULL";
    }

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
        (string SelectionPredicate, string RasterExpr) filter,
        List<(string Name, object Value)> parameters)
        => !request.DateTime.HasValue && !request.DateTimeFrom.HasValue
            ? BuildUnfilteredWindowCtes(filter)
            : BuildTemporalWindowCtes(request, filter, parameters);

    private static string BuildUnfilteredWindowCtes((string SelectionPredicate, string RasterExpr) filter)
        => BuildFilteredAndWindowedCtes("TRUE", filter);

    private static string BuildFilteredAndWindowedCtes(
        string sourcePredicate,
        (string SelectionPredicate, string RasterExpr) filter)
        => $$"""
            filtered AS MATERIALIZED (
                SELECT id, srid, scale_x, scale_y, skew_x, skew_y, effective_acquisition, created_at, layer_order,
                       fourth_band_is_alpha
                FROM source
                WHERE {{sourcePredicate}}{{filter.SelectionPredicate}}
            ),
            windowed AS (
                SELECT {{filter.RasterExpr}} AS rast, effective_acquisition, created_at, id, layer_order
                FROM filtered
            )
            """;

    private static string BuildTemporalWindowCtes(
        MapRenderRequest request,
        (string SelectionPredicate, string RasterExpr) filter,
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
                filter)}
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
        var hasBboxSrid = bboxSrid is > 0;
        var hasOutputSrid = effectiveOutputSrid is > 0;
        var targetSridExpr = hasOutputSrid ? "@outputSrid" : "ST_SRID(frame_sample.rast)";
        var sourceSridExpr = hasBboxSrid ? "@bboxSrid" : "ST_SRID(frame_sample.rast)";
        var envelopeExpr = $"ST_MakeEnvelope(@bboxMinX, @bboxMinY, @bboxMaxX, @bboxMaxY, {sourceSridExpr})";

        if ((hasBboxSrid && hasOutputSrid && bboxSrid == effectiveOutputSrid) || (!hasBboxSrid && !hasOutputSrid))
        {
            return (envelopeExpr, targetSridExpr);
        }

        return (TransformEnvelope(envelopeExpr, sourceSridExpr, targetSridExpr), targetSridExpr);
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
