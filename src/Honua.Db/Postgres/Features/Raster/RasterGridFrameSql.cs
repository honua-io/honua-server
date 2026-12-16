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
    // projected footprint wraps across +-180 degrees.
    internal static string FootprintInCrs(string footprintExpression, string targetSridExpression)
        => $"""
            (
                WITH {FootprintSplitCtes(footprintExpression, targetSridExpression)}
                SELECT CASE
                           WHEN split_geo IS NULL THEN ST_Transform(native_geom, target_srid)
                           WHEN target_srid = geo_srid THEN split_geo
                           ELSE {TransformSplitFootprintSql()}
                       END
                FROM fp_wrapped
            )
            """;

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

    // Yields each unskewed sub-grid aligned to gridExpression that meets an antimeridian-split
    // footprint part, with one cell to spare; yields the whole grid when no crop is needed.
    internal static string GridsOverRaster(string footprintExpression, string gridExpression)
    {
        var keepWholeGrid = KeepWholeGridPredicate(footprintExpression, gridExpression);
        return $"""
            SELECT {gridExpression} AS grid
            WHERE {keepWholeGrid}
            UNION ALL
            SELECT ST_MakeEmptyRaster(
                       (c.c1 - c.c0)::integer,
                       (c.r1 - c.r0)::integer,
                       ST_UpperLeftX({gridExpression}) + c.c0 * ST_ScaleX({gridExpression}),
                       ST_UpperLeftY({gridExpression}) + c.r0 * ST_ScaleY({gridExpression}),
                       ST_ScaleX({gridExpression}), ST_ScaleY({gridExpression}), 0, 0, ST_SRID({gridExpression})) AS grid
            FROM ST_Dump(
                CASE WHEN {keepWholeGrid} THEN NULL
                     ELSE {FootprintInCrs($"ST_Envelope({footprintExpression})", $"ST_SRID({gridExpression})")}
                END
            ) f
            CROSS JOIN LATERAL (SELECT
                GREATEST(0, floor((ST_XMin(f.geom) - ST_UpperLeftX({gridExpression})) / ST_ScaleX({gridExpression})) - 1) AS c0,
                LEAST(ST_Width({gridExpression}), ceil((ST_XMax(f.geom) - ST_UpperLeftX({gridExpression})) / ST_ScaleX({gridExpression})) + 1) AS c1,
                GREATEST(0, floor((ST_YMax(f.geom) - ST_UpperLeftY({gridExpression})) / ST_ScaleY({gridExpression})) - 1) AS r0,
                LEAST(ST_Height({gridExpression}), ceil((ST_YMin(f.geom) - ST_UpperLeftY({gridExpression})) / ST_ScaleY({gridExpression})) + 1) AS r1) c
            WHERE NOT ST_IsEmpty(f.geom) AND c.c1 > c.c0 AND c.r1 > c.r0
            """;
    }

    // Evaluates sampleExpression over each cropped sub-grid and frames all resulting parts onto input.Grid.
    internal static string FrameSampledOverRaster(RasterSampleInput input, string sampleExpression)
        => $"""
            (
                WITH sample_input AS MATERIALIZED (
                    SELECT {input.Raster} AS rast, {input.Grid} AS grid, {input.Footprint} AS footprint
                ),
                sample_grids AS (
                    SELECT g.grid
                    FROM (SELECT rast, grid, footprint FROM sample_input WHERE rast IS NOT NULL) i
                    CROSS JOIN LATERAL ({GridsOverRaster("i.footprint", "i.grid")}) g
                    WHERE g.grid IS NOT NULL
                ),
                sampled_parts AS MATERIALIZED (
                    SELECT {sampleExpression} AS rast
                    FROM sample_input i, sample_grids g
                ),
                sampled_valid AS MATERIALIZED (
                    SELECT rast FROM sampled_parts WHERE rast IS NOT NULL
                ),
                sampled_summary AS MATERIALIZED (
                    SELECT count(*) AS part_count,
                           (SELECT rast FROM sampled_valid LIMIT 1) AS first_rast
                    FROM sampled_valid
                )
                SELECT CASE
                    WHEN s.part_count = 0 THEN NULL
                    WHEN s.part_count = 1
                         AND ST_SameAlignment(s.first_rast, i.grid)
                         AND {MatchesGridExtentPredicate("s.first_rast", "i.grid")}
                    THEN s.first_rast
                    WHEN s.part_count = 1 AND {CanDirectClipPredicate("s.first_rast", "i.grid")}
                    THEN ST_Clip(s.first_rast, ST_Envelope(i.grid), TRUE)
                    ELSE ({BuildCanvasFramedPartsSql("s.first_rast", "sampled_valid", "i.grid")})
                END
                FROM sample_input i, sampled_summary s
                WHERE s.part_count > 0
            )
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

    private static string FootprintSplitCtes(string footprintExpression, string targetSridExpression)
        => $"""
            fp_input AS (
                SELECT {footprintExpression} AS geom, {targetSridExpression} AS target_srid
            ),
            fp_dense AS (
                SELECT ST_Segmentize(
                           geom,
                           GREATEST(ST_XMax(geom) - ST_XMin(geom), ST_YMax(geom) - ST_YMin(geom), 1e-9) / 64
                       ) AS geom,
                       target_srid,
                       CASE WHEN target_srid IN ({DatumTransformSql.GeographicSridListLiteral})
                            THEN target_srid ELSE 4326 END AS geo_srid
                FROM fp_input
                WHERE geom IS NOT NULL AND NOT ST_IsEmpty(geom)
            ),
            fp_geo AS (
                SELECT geom AS native_geom, ST_Transform(geom, geo_srid) AS geo_geom, target_srid, geo_srid
                FROM fp_dense
            ),
            fp_shifted AS (
                SELECT native_geom, geo_geom, ST_ShiftLongitude(geo_geom) AS shifted_geo, target_srid, geo_srid
                FROM fp_geo
            ),
            fp_wrapped AS (
                SELECT native_geom, target_srid, geo_srid,
                       CASE WHEN ST_XMax(geo_geom) - ST_XMin(geo_geom) > 180
                             AND ST_XMax(shifted_geo) - ST_XMin(shifted_geo) <= 180
                            THEN ST_WrapX(shifted_geo, 180.0, -360.0) END AS split_geo
                FROM fp_shifted
            )
            """;

    private static string TransformSplitFootprintSql()
        => $"""
            (
                SELECT ST_CollectionExtract(
                    ST_Collect(
                        ST_Transform(
                            CASE WHEN target_srid = 3857
                                 THEN ST_CollectionExtract(
                                     ST_Intersection(p.geom, {DatumTransformSql.BuildWebMercatorClipEnvelope(4326)}),
                                     3)
                                 ELSE p.geom END,
                            target_srid)),
                    3)
                FROM ST_Dump(split_geo) p
                WHERE NOT ST_IsEmpty(p.geom)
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
