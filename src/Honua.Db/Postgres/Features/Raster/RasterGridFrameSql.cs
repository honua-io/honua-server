// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Features.Raster;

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

    // The cells of an unskewed grid that lie over the raster footprint, with one cell to spare,
    // as a grid aligned to it; NULL when none do. A projected raster CRS is defined only near its
    // area of use, so grid cells far from the raster cannot be transformed into it. Other grids
    // are returned unchanged.
    internal static string GridOverRaster(string footprintExpression, string gridExpression)
        => $"""
            (SELECT CASE
                WHEN {KeepsWindowCrs("ST_SRID(i.footprint)", "ST_SRID(i.grid)")}
                     OR ST_SkewX(i.grid) <> 0 OR ST_SkewY(i.grid) <> 0
                     OR ST_ScaleX(i.grid) <= 0 OR ST_ScaleY(i.grid) >= 0
                THEN i.grid
                ELSE (SELECT CASE WHEN c.c1 > c.c0 AND c.r1 > c.r0
                                  THEN ST_MakeEmptyRaster((c.c1 - c.c0)::integer, (c.r1 - c.r0)::integer,
                                           ST_UpperLeftX(i.grid) + c.c0 * ST_ScaleX(i.grid),
                                           ST_UpperLeftY(i.grid) + c.r0 * ST_ScaleY(i.grid),
                                           ST_ScaleX(i.grid), ST_ScaleY(i.grid), 0, 0, ST_SRID(i.grid)) END
                      FROM (SELECT ST_Transform(ST_Segmentize(e.geom,
                                       GREATEST(ST_XMax(e.geom) - ST_XMin(e.geom), ST_YMax(e.geom) - ST_YMin(e.geom), 1e-9) / 64),
                                   ST_SRID(i.grid)) AS geom
                            FROM (SELECT ST_Envelope(i.footprint) AS geom) e) f
                      CROSS JOIN LATERAL (SELECT
                          GREATEST(0, floor((ST_XMin(f.geom) - ST_UpperLeftX(i.grid)) / ST_ScaleX(i.grid)) - 1) AS c0,
                          LEAST(ST_Width(i.grid), ceil((ST_XMax(f.geom) - ST_UpperLeftX(i.grid)) / ST_ScaleX(i.grid)) + 1) AS c1,
                          GREATEST(0, floor((ST_YMax(f.geom) - ST_UpperLeftY(i.grid)) / ST_ScaleY(i.grid)) - 1) AS r0,
                          LEAST(ST_Height(i.grid), ceil((ST_YMin(f.geom) - ST_UpperLeftY(i.grid)) / ST_ScaleY(i.grid)) + 1) AS r1) c)
             END
             FROM (SELECT {footprintExpression} AS footprint, {gridExpression} AS grid) i)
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
                    WHEN ST_NumBands(i.rast) = 1 AND ST_BandNoDataValue(i.rast, 1) IS NOT NULL
                        AND ST_ScaleX(i.rast) > 0 AND ST_ScaleY(i.rast) < 0
                        AND ST_SkewX(i.rast) = 0 AND ST_SkewY(i.rast) = 0
                        AND ST_SameAlignment(i.rast, i.grid)
                        AND ST_Covers(ST_ConvexHull(i.rast), ST_ConvexHull(i.grid))
                    THEN ST_Clip(i.rast, ST_Envelope(i.grid), TRUE)
                    ELSE ({BuildCanvasFramedRasterSql()})
                END
                FROM frame_input i
                WHERE i.rast IS NOT NULL
            )
            """;

    private static string BuildCanvasFramedRasterSql()
        => $"""
            WITH frame_canvas AS (
                SELECT ST_AddBand(i.grid, ARRAY(
                           SELECT ROW(NULL, m.pixeltype, COALESCE(m.nodatavalue, 0), COALESCE(m.nodatavalue, 0))::addbandarg
                           FROM ST_BandMetaData(i.rast, ARRAY[]::integer[]) AS m
                           WHERE m.bandnum IS NOT NULL
                           ORDER BY m.bandnum)) AS rast
            ),
            frame_union AS (
                SELECT ST_Union(layers.rast, 'LAST' ORDER BY layers.layer_order) AS rast
                FROM (
                    SELECT rast, 1 AS layer_order FROM frame_canvas
                    UNION ALL
                    SELECT i.rast AS rast, 2 AS layer_order
                ) layers
            ),
            frame_clipped AS MATERIALIZED (
                SELECT CASE
                    WHEN {MatchesGridExtentPredicate("u.rast", "i.grid")}
                    THEN u.rast
                    ELSE ST_Clip(u.rast, ST_Envelope(i.grid), TRUE)
                END AS rast
                FROM frame_union u
            )
            SELECT CASE
                WHEN NOT EXISTS (
                    SELECT 1
                    FROM generate_series(1, ST_NumBands(i.rast)) AS n
                    WHERE ST_BandNoDataValue(i.rast, n) IS NULL
                ) THEN c.rast
                WHEN ST_NumBands(i.rast) = 1 THEN ST_SetBandNoDataValue(c.rast, 1, NULL::double precision)
                ELSE ST_AddBand(i.grid, ARRAY(
                    SELECT ST_SetBandNoDataValue(ST_Band(c.rast, n), 1, ST_BandNoDataValue(i.rast, n))
                    FROM generate_series(1, ST_NumBands(i.rast)) AS n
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
