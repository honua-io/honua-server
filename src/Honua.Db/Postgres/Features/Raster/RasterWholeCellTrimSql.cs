// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Raster;

internal static class RasterWholeCellTrimSql
{
    // Region edges this close to a cell edge, in cells, lie on it.
    private const string EdgeTolerance = "1e-6";

    // Trims a raster to the cells that the bounding box of a region touches. ST_Clip alone fills the cells that an
    // edge of the box cuts through, so the clip runs on a grid of unit cells with the box exactly on cell edges.
    // The cells of a rotated raster do not line up with the box, so that raster keeps the plain clip.
    internal static string Trim(string rasterExpression, string regionExpression)
        => $"""
            (SELECT CASE
                WHEN ST_SkewX(t.source) <> 0 OR ST_SkewY(t.source) <> 0 THEN ST_Clip(t.source, t.region)
                ELSE (
                    SELECT ST_SetGeoReference(
                        ST_Clip(
                            ST_SetGeoReference(t.source, 0, 0, 1, -1, 0, 0),
                            ST_MakeEnvelope(x.first_edge, -y.last_edge, x.last_edge, -y.first_edge, ST_SRID(t.source))),
                        ST_UpperLeftX(t.source) + x.first_edge * ST_ScaleX(t.source),
                        ST_UpperLeftY(t.source) + y.first_edge * ST_ScaleY(t.source),
                        ST_ScaleX(t.source), ST_ScaleY(t.source), 0, 0)
                    FROM LATERAL {TouchedCells("X", "ST_Width")} x,
                         LATERAL {TouchedCells("Y", "ST_Height")} y
                    WHERE x.last_edge > x.first_edge AND y.last_edge > y.first_edge)
                END
             FROM (SELECT {rasterExpression} AS source, {regionExpression} AS region OFFSET 0) t)
            """;

    // A parallel curves in a projected CRS, so the corners alone can miss rows that the edge between them crosses.
    internal static string ReprojectedRegion(string regionExpression, string targetSridExpression)
        => $"ST_Transform({RasterBlockSql.Densified(regionExpression)}, {targetSridExpression})";

    private static string TouchedCells(string axis, string cellCount)
        => $"""
            (SELECT GREATEST(start.cell, 0) AS first_edge,
                    LEAST(GREATEST(ceil(span.high - {EdgeTolerance}), start.cell + 1), span.cells) AS last_edge
             FROM (SELECT LEAST(ends.a, ends.b) AS low, GREATEST(ends.a, ends.b) AS high, {cellCount}(t.source) AS cells
                   FROM (SELECT (ST_{axis}Min(t.region) - ST_UpperLeft{axis}(t.source)) / ST_Scale{axis}(t.source) AS a,
                                (ST_{axis}Max(t.region) - ST_UpperLeft{axis}(t.source)) / ST_Scale{axis}(t.source) AS b) ends) span,
                  LATERAL (SELECT CASE WHEN abs(span.low - span.cells) <= {EdgeTolerance} THEN span.cells - 1
                                       ELSE floor(span.low + {EdgeTolerance}) END AS cell) start)
            """;
}
