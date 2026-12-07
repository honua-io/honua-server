// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct RasterOutputSize(int Columns, int Rows);

// Builds scalar SQL expressions that assemble a raster from the raster_blocks rows of one
// raster_data row. Only blocks whose extent meets the window are read.
internal sealed class RasterBlockSql
{
    internal const string MigrationResourceName = "Honua.Postgres.Migrations.009_CreateRasterBlocks.sql";

    // Neighbourhood resamplers (bilinear, cubic) and edge-pixel clips read past the window edge.
    private const int WindowMarginCells = 2;

    // Densifying the window before reprojection keeps curved edges inside the envelope.
    private const int WindowEdgeSegments = 32;

    private readonly string _blocksTable;
    private readonly string _restoreNoDataFunction;

    public RasterBlockSql(string? schemaName)
    {
        _blocksTable = SchemaSearchPath.QualifyTable("raster_blocks", schemaName);
        _restoreNoDataFunction = SchemaSearchPath.QualifyTable("restore_block_nodata", schemaName);
    }

    public string All(string row)
        => $"""
            (SELECT {_restoreNoDataFunction}(ST_Union(b.rast), max(b.band_nodata))
             FROM {_blocksTable} b
             WHERE b.raster_data_id = {row}.id AND b.overview_factor = 1)
            """;

    // One block of the coarsest level: the raster's band layout without reading its pixels.
    public string Coarsest(string row)
        => $"""
            (SELECT {_restoreNoDataFunction}(b.rast, b.band_nodata)
             FROM {_blocksTable} b
             WHERE b.raster_data_id = {row}.id
             ORDER BY b.overview_factor DESC, b.id
             LIMIT 1)
            """;

    public string NativeWindow(string row, string geometry)
        => Window(row, geometry, "1");

    // A framed, nearest-neighbour native TIFF can discard surplus block pixels before union.
    public string NativeExportWindow(string row, string geometry)
        => Window(row, geometry, "1", preclipNativeExport: true);

    // Reads the coarsest overview level whose cells are no larger than the cells of the window
    // rendered at outputSize. Geometry needs a known SRID, or SRID 0 for the raster's own.
    public string RequestWindow(string row, string geometry, RasterOutputSize outputSize)
    {
        var columns = outputSize.Columns.ToString(CultureInfo.InvariantCulture);
        var rows = outputSize.Rows.ToString(CultureInfo.InvariantCulture);
        var requestCell = $"""
            LEAST(
                (ST_XMax(window_request.geom) - ST_XMin(window_request.geom)) / {columns}.0,
                (ST_YMax(window_request.geom) - ST_YMin(window_request.geom)) / {rows}.0)
            """;
        var factor = $"""
            LEAST(
                (SELECT max(levels.overview_factor) FROM {_blocksTable} levels WHERE levels.raster_data_id = {row}.id),
                power(2, floor(ln(GREATEST({requestCell} / window_request.cell, 1.0)) / ln(2.0) + 1e-9)))::integer
            """;
        return Window(row, geometry, factor);
    }

    private string Window(string row, string geometry, string factor, bool preclipNativeExport = false)
    {
        var rasterSrid = $"ST_SRID({row}.raster)";
        var margin = WindowMarginCells.ToString(CultureInfo.InvariantCulture);
        var segments = WindowEdgeSegments.ToString(CultureInfo.InvariantCulture);
        var level = preclipNativeExport
            ? $"""
                window_level AS MATERIALIZED (
                    SELECT 1 AS factor, ST_Expand(window_request.geom, {margin} * window_request.cell) AS halo,
                           {rasterSrid} = @clipSrid AND
                           abs((ST_XMax(window_request.geom) - ST_XMin(window_request.geom)) / @outputWidth - ST_ScaleX({row}.raster))
                               <= 1e-9 * abs(ST_ScaleX({row}.raster)) AND
                           abs((ST_YMax(window_request.geom) - ST_YMin(window_request.geom)) / @outputHeight + ST_ScaleY({row}.raster))
                               <= 1e-9 * abs(ST_ScaleY({row}.raster)) AS native_grid
                    FROM window_request)
                """
            : $"""
                window_level AS (
                    SELECT {factor} AS factor, window_request.geom, window_request.cell
                    FROM window_request)
                """;
        var pixels = preclipNativeExport
            ? """
                CASE WHEN window_level.native_grid
                    AND ST_ScaleX(b.rast) > 0 AND ST_ScaleY(b.rast) < 0
                    AND ST_SkewX(b.rast) = 0 AND ST_SkewY(b.rast) = 0
                    AND ST_NumBands(b.rast) = 1 AND cardinality(b.band_nodata) = 1
                    AND b.band_nodata[1] IS NOT NULL AND ST_BandNoDataValue(b.rast,1) = b.band_nodata[1]
                    AND ST_BandPixelType(b.rast,1) IN ('8BUI','8BSI','16BUI','16BSI','32BUI','32BSI')
                    THEN ST_Clip(b.rast,window_level.halo,TRUE) ELSE b.rast END
                """
            : "b.rast";
        var halo = preclipNativeExport
            ? "window_level.halo"
            : $"ST_Expand(window_level.geom, {margin} * window_level.cell * window_level.factor)";
        return $"""
            (WITH window_envelope AS (
                 SELECT ST_Envelope({geometry}) AS geom
             ),
             window_densified AS (
                 SELECT ST_Segmentize(s.geom,
                            GREATEST(ST_XMax(s.geom) - ST_XMin(s.geom), ST_YMax(s.geom) - ST_YMin(s.geom), 1e-9) / {segments}) AS geom
                 FROM window_envelope s
             ),
             window_request AS (
                 SELECT ST_Envelope(CASE WHEN ST_SRID(d.geom) IN (0, {rasterSrid}) OR {rasterSrid} = 0
                                         THEN ST_SetSRID(d.geom, {rasterSrid})
                                         ELSE ST_Transform(d.geom, {rasterSrid}) END) AS geom,
                        GREATEST(abs(ST_ScaleX({row}.raster)) + abs(ST_SkewX({row}.raster)),
                                 abs(ST_ScaleY({row}.raster)) + abs(ST_SkewY({row}.raster))) AS cell
                 FROM window_densified d
             ),
             {level}
             SELECT {_restoreNoDataFunction}(ST_Union({pixels}), max(b.band_nodata))
             FROM window_level
             JOIN {_blocksTable} b ON b.raster_data_id = {row}.id AND b.overview_factor = window_level.factor
             WHERE b.extent && ST_SetSRID({halo}, 0))
            """;
    }
}
