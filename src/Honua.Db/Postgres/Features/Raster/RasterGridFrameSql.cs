// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct RasterSampleInput(string Raster, string Grid, string Footprint);

internal static class RasterGridFrameSql
{
    // Frozen framing SQL embedded in migration 008_AddRasterSamplingFunctions.sql.
    // Do not modify without a forward migration; VerifyFunctionsAsync checks pg_proc.prosrc verbatim.
    internal static string FrameAlignedRasterV1(string rasterExpression, string gridExpression)
        => $"""
            (
                WITH frame_input AS MATERIALIZED (
                    SELECT {rasterExpression} AS rast, {gridExpression} AS grid
                ),
                frame_canvas AS (
                    SELECT ST_AddBand(i.grid, ARRAY(
                               SELECT ROW(NULL, m.pixeltype, COALESCE(m.nodatavalue, 0), COALESCE(m.nodatavalue, 0))::addbandarg
                               FROM generate_series(1, ST_NumBands(i.rast)) AS n,
                                    LATERAL ST_BandMetaData(i.rast, n) AS m
                               ORDER BY n)) AS rast
                    FROM frame_input i
                    WHERE i.rast IS NOT NULL
                ),
                frame_union AS (
                    SELECT ST_Union(layers.rast, 'LAST' ORDER BY layers.layer_order) AS rast
                    FROM (
                        SELECT rast, 1 AS layer_order FROM frame_canvas
                        UNION ALL
                        SELECT rast, 2 AS layer_order FROM frame_input WHERE rast IS NOT NULL
                    ) layers
                ),
                frame_clipped AS MATERIALIZED (
                    SELECT ST_Clip(u.rast, ST_Envelope(i.grid), TRUE) AS rast
                    FROM frame_union u, frame_input i
                    WHERE i.rast IS NOT NULL
                )
                SELECT ST_AddBand(i.grid, ARRAY(
                    SELECT ST_SetBandNoDataValue(ST_Band(c.rast, n), 1, ST_BandNoDataValue(i.rast, n))
                    FROM generate_series(1, ST_NumBands(i.rast)) AS n
                    ORDER BY n), 1)
                FROM frame_clipped c, frame_input i
                WHERE i.rast IS NOT NULL
            )
            """;

    // True when a window in windowSrid can be used in the raster CRS as it is: the CRSs match, one
    // is unknown, or the raster CRS is geographic and accepts any window.
    internal static string KeepsWindowCrs(string rasterSrid, string windowSrid)
        => $"({rasterSrid} IN (0, {windowSrid}) OR {windowSrid} = 0 OR {rasterSrid} IN ({DatumTransformSql.GeographicSridListLiteral}))";

    // Projects a raster footprint into targetSrid, splitting at the antimeridian when a densified
    // projected footprint wraps across +-180 degrees and clipping latitudes before Web Mercator transforms.
    internal static string FootprintInCrs(string footprintExpression, string targetSridExpression)
    {
        var mercatorBox = DatumTransformSql.BuildWebMercatorClipEnvelope(4326);
        var maxLat = DatumTransformSql.WebMercatorMaxLatitudeLiteral;
        return $"""
            (SELECT CASE
                 WHEN ST_SRID(d) = t THEN d
                 WHEN t = 3857 THEN CASE
                     WHEN w IS NOT NULL THEN ST_Transform(ST_ClipByBox2D(w, {mercatorBox}), 3857)
                     WHEN ST_XMax(g) - ST_XMin(g) > 180 THEN ST_Transform(ST_ClipByBox2D(ST_Envelope(g), {mercatorBox}), 3857)
                     WHEN ST_YMin(g) < -{maxLat} OR ST_YMax(g) > {maxLat} THEN ST_Transform(ST_ClipByBox2D(g, {mercatorBox}), 3857)
                     ELSE ST_Transform(d, 3857)
                 END
                 WHEN t = gs THEN CASE
                     WHEN w IS NOT NULL THEN w
                     WHEN ST_XMax(g) - ST_XMin(g) > 180 THEN ST_Envelope(g)
                     ELSE g
                 END
                 WHEN w IS NULL THEN ST_Transform(d, t)
                 ELSE ST_Transform(w, t)
             END
             FROM (SELECT d, t, gs, g,
                          CASE WHEN ST_XMax(g) - ST_XMin(g) > 180 AND ST_XMax(s) - ST_XMin(s) <= 180
                               THEN ST_WrapX(s, 180.0, -360.0) END AS w
                   FROM (SELECT d, t, gs, g, ST_ShiftLongitude(g) AS s
                         FROM (SELECT d, t, gs, ST_Transform(d, gs) AS g
                               FROM (SELECT ST_Segmentize(e, GREATEST(ST_XMax(e) - ST_XMin(e), ST_YMax(e) - ST_YMin(e), 1e-9) / 64) AS d,
                                            t, CASE WHEN t IN ({DatumTransformSql.GeographicSridListLiteral}) THEN t ELSE 4326 END AS gs
                                     FROM (SELECT {footprintExpression} AS e, {targetSridExpression} AS t) a
                                     WHERE e IS NOT NULL AND NOT ST_IsEmpty(e)) b) c) x) q)
            """;
    }

    // Yields distinct (x, y) Web Mercator tile indices intersecting each antimeridian-split part
    // of envelopeExpression at @zoom.
    internal static string MercatorTileCandidates(string envelopeExpression, int sourceSrid)
    {
        var mercatorEnvelope = GeographicSridClassifier.IsGeographicSrid(sourceSrid)
            || sourceSrid is 0 or RasterWebMercatorSql.TileSrid
            ? RasterWebMercatorSql.BuildEnvelopeExpression(envelopeExpression, sourceSrid)
            : FootprintInCrs(envelopeExpression, RasterWebMercatorSql.TileSrid.ToString(CultureInfo.InvariantCulture));
        return $"""
            SELECT DISTINCT x, y
            FROM ST_Dump({mercatorEnvelope}) AS env_part,
            LATERAL generate_series(
                GREATEST(0, floor(ST_XMin(env_part.geom) / (40075016.686 / (1 << @zoom)))::int + (1 << (@zoom - 1))),
                LEAST((1 << @zoom) - 1, floor(ST_XMax(env_part.geom) / (40075016.686 / (1 << @zoom)))::int + (1 << (@zoom - 1)))
            ) AS x,
            LATERAL generate_series(
                GREATEST(0, ((1 << (@zoom - 1)) - floor(ST_YMax(env_part.geom) / (40075016.686 / (1 << @zoom)))::int - 1)),
                LEAST((1 << @zoom) - 1, ((1 << (@zoom - 1)) - floor(ST_YMin(env_part.geom) / (40075016.686 / (1 << @zoom)))::int))
            ) AS y
            WHERE NOT ST_IsEmpty(env_part.geom)
            """;
    }

    // Yields up to two unskewed sub-grids aligned to gridExpression (one per antimeridian-split
    // footprint part, with one cell to spare); yields the whole grid when no crop is needed.
    // Avoids ST_Dump (prorows=1000) so PostgreSQL keeps estimated row count at <= 2 and does not
    // trigger expensive LLVM JIT compilation on queries run with jit = on.
    internal static string GridsOverRaster(string footprintExpression, string gridExpression)
    {
        var keepWholeGrid = KeepWholeGridPredicate(footprintExpression, gridExpression);
        return $"""
            WITH grid_parts AS MATERIALIZED (
                SELECT CASE WHEN {keepWholeGrid} THEN {gridExpression}
                            ELSE {CropGridToPartSql("ST_GeometryN(fp.geom, 1)", gridExpression)} END AS g1,
                       CASE WHEN NOT {keepWholeGrid} AND ST_NumGeometries(fp.geom) >= 2
                            THEN {CropGridToPartSql("ST_GeometryN(fp.geom, 2)", gridExpression)} END AS g2
                FROM (SELECT CASE WHEN {keepWholeGrid} THEN NULL
                                  ELSE {FootprintInCrs($"ST_Envelope({footprintExpression})", $"ST_SRID({gridExpression})")} END AS geom) fp
            )
            SELECT g1 AS grid FROM grid_parts WHERE g1 IS NOT NULL
            UNION ALL
            SELECT g2 AS grid FROM grid_parts WHERE g2 IS NOT NULL
            """;
    }

    // Evaluates sampleExpression over each cropped sub-grid and frames all resulting parts onto input.Grid.
    internal static string FrameSampledOverRaster(RasterSampleInput input, string sampleExpression)
    {
        var sampled = $"""
            (
                WITH sample_input AS MATERIALIZED (
                    SELECT {input.Raster} AS rast, {input.Grid} AS grid, {input.Footprint} AS footprint
                ),
                sampled_parts AS MATERIALIZED (
                    SELECT {sampleExpression} AS rast
                    FROM sample_input i
                    CROSS JOIN LATERAL ({GridsOverRaster("i.footprint", "i.grid")}) g
                    WHERE i.rast IS NOT NULL AND g.grid IS NOT NULL
                )
                SELECT CASE WHEN count(*) = 0 THEN NULL
                            WHEN count(*) = 1 THEN (array_agg(rast))[1]
                            ELSE ST_Union(rast, 'LAST') END
                FROM sampled_parts
                WHERE rast IS NOT NULL
            )
            """;
        return FrameAlignedRaster(sampled, input.Grid);
    }

    private static string CropGridToPartSql(string partGeometryExpression, string gridExpression)
        => $"""
            (SELECT CASE WHEN c.c1 > c.c0 AND c.r1 > c.r0
                         THEN ST_MakeEmptyRaster(
                             (c.c1 - c.c0)::integer,
                             (c.r1 - c.r0)::integer,
                             ST_UpperLeftX({gridExpression}) + c.c0 * ST_ScaleX({gridExpression}),
                             ST_UpperLeftY({gridExpression}) + c.r0 * ST_ScaleY({gridExpression}),
                             ST_ScaleX({gridExpression}), ST_ScaleY({gridExpression}), 0, 0, ST_SRID({gridExpression})) END
             FROM (SELECT {partGeometryExpression} AS geom) p
             CROSS JOIN LATERAL (SELECT
                 GREATEST(0, floor((ST_XMin(p.geom) - ST_UpperLeftX({gridExpression})) / NULLIF(ST_ScaleX({gridExpression}), 0)) - 1) AS c0,
                 LEAST(ST_Width({gridExpression}), ceil((ST_XMax(p.geom) - ST_UpperLeftX({gridExpression})) / NULLIF(ST_ScaleX({gridExpression}), 0)) + 1) AS c1,
                 GREATEST(0, floor((ST_YMax(p.geom) - ST_UpperLeftY({gridExpression})) / NULLIF(ST_ScaleY({gridExpression}), 0)) - 1) AS r0,
                 LEAST(ST_Height({gridExpression}), ceil((ST_YMin(p.geom) - ST_UpperLeftY({gridExpression})) / NULLIF(ST_ScaleY({gridExpression}), 0)) + 1) AS r1) c
             WHERE p.geom IS NOT NULL AND NOT ST_IsEmpty(p.geom))
            """;

    internal static string FrameAlignedRaster(string rasterExpression, string gridExpression)
        => $"""
            (
                WITH frame_input AS MATERIALIZED (
                    SELECT {rasterExpression} AS rast, {gridExpression} AS grid
                )
                SELECT CASE
                    WHEN i.rast IS NULL THEN NULL
                    WHEN ST_SameAlignment(i.rast, i.grid) AND {MatchesGridExtentPredicate("i.rast", "i.grid")}
                    THEN i.rast
                    WHEN {CanDirectClipPredicate("i.rast", "i.grid")}
                    THEN ST_Clip(i.rast, ST_Envelope(i.grid), TRUE)
                    ELSE ({BuildCanvasFramedPartsSql("i.rast", "(SELECT i.rast AS rast)", "i.grid")})
                END
                FROM frame_input i
                WHERE i.rast IS NOT NULL
            )
            """;

    private static string KeepWholeGridPredicate(string footprintExpression, string gridExpression)
        => $"""
            ({KeepsWindowCrs($"ST_SRID({footprintExpression})", $"ST_SRID({gridExpression})")}
             OR ST_SkewX({gridExpression}) <> 0 OR ST_SkewY({gridExpression}) <> 0
             OR ST_ScaleX({gridExpression}) <= 0 OR ST_ScaleY({gridExpression}) >= 0)
            """;

    private static string CanDirectClipPredicate(string rasterExpr, string gridExpr)
        => $"""
            ST_NumBands({rasterExpr}) = 1 AND ST_BandNoDataValue({rasterExpr}, 1) IS NOT NULL
            AND ST_ScaleX({rasterExpr}) > 0 AND ST_ScaleY({rasterExpr}) < 0
            AND ST_SkewX({rasterExpr}) = 0 AND ST_SkewY({rasterExpr}) = 0
            AND ST_SameAlignment({rasterExpr}, {gridExpr})
            AND ST_Covers(ST_ConvexHull({rasterExpr}), ST_ConvexHull({gridExpr}))
            """;

    private static string BuildCanvasFramedPartsSql(string sampleRastExpr, string partsSourceExpr, string gridExpr)
        => $"""
            WITH frame_canvas AS (
                SELECT ST_AddBand({gridExpr}, ARRAY(
                           SELECT ROW(NULL, m.pixeltype, COALESCE(m.nodatavalue, 0), COALESCE(m.nodatavalue, 0))::addbandarg
                           FROM ST_BandMetaData({sampleRastExpr}, ARRAY[]::integer[]) AS m
                           WHERE m.bandnum IS NOT NULL
                           ORDER BY m.bandnum)) AS rast
            ),
            frame_union AS (
                SELECT ST_Union(layers.rast, 'LAST' ORDER BY layers.layer_order) AS rast
                FROM (
                    SELECT rast, 1 AS layer_order FROM frame_canvas
                    UNION ALL
                    SELECT rast, 2 AS layer_order FROM {partsSourceExpr}
                ) layers
            ),
            frame_clipped AS MATERIALIZED (
                SELECT CASE
                    WHEN {MatchesGridExtentPredicate("u.rast", gridExpr)}
                    THEN u.rast
                    ELSE ST_Clip(u.rast, ST_Envelope({gridExpr}), TRUE)
                END AS rast
                FROM frame_union u
            )
            SELECT CASE
                WHEN NOT EXISTS (
                    SELECT 1
                    FROM generate_series(1, ST_NumBands({sampleRastExpr})) AS n
                    WHERE ST_BandNoDataValue({sampleRastExpr}, n) IS NULL
                ) THEN c.rast
                WHEN ST_NumBands({sampleRastExpr}) = 1 THEN ST_SetBandNoDataValue(c.rast, 1, NULL::double precision)
                ELSE ST_AddBand({gridExpr}, ARRAY(
                    SELECT ST_SetBandNoDataValue(ST_Band(c.rast, n), 1, ST_BandNoDataValue({sampleRastExpr}, n))
                    FROM generate_series(1, ST_NumBands({sampleRastExpr})) AS n
                    ORDER BY n), 1)
            END
            FROM frame_clipped c
            """;

    private static string MatchesGridExtentPredicate(string rasterExpr, string gridExpr)
        => $"""
            ST_Width({rasterExpr}) = ST_Width({gridExpr})
            AND ST_Height({rasterExpr}) = ST_Height({gridExpr})
            AND abs(ST_UpperLeftX({rasterExpr}) - ST_UpperLeftX({gridExpr})) <= abs(ST_ScaleX({gridExpr})) * 1e-6
            AND abs(ST_UpperLeftY({rasterExpr}) - ST_UpperLeftY({gridExpr})) <= abs(ST_ScaleY({gridExpr})) * 1e-6
            """;
}
