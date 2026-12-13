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
    internal const string DropPayloadMigrationResourceName = "Honua.Postgres.Migrations.260_DropRasterDataPayload.sql";

    // Neighbourhood resamplers (bilinear, cubic) and edge-pixel clips read past the window edge.
    private const int WindowMarginCells = 2;

    // Densifying the window before reprojection keeps curved edges inside the envelope.
    private const int WindowEdgeSegments = 32;

    private readonly string _blocksTable;
    private readonly string _restoreNoDataFunction;
    private readonly string _insertRasterFunction;

    public RasterBlockSql(string? schemaName)
    {
        _blocksTable = SchemaSearchPath.QualifyTable("raster_blocks", schemaName);
        _restoreNoDataFunction = SchemaSearchPath.QualifyTable("restore_block_nodata", schemaName);
        _insertRasterFunction = SchemaSearchPath.QualifyTable("insert_raster_data", schemaName);
    }

    public string InsertRasterFunction => _insertRasterFunction;

    private string NativePixels => $"{_restoreNoDataFunction}(ST_Union(b.rast), max(b.band_nodata))";

    public string All(string row)
        => $"""
            (SELECT {NativePixels}
             FROM {_blocksTable} b
             WHERE b.raster_data_id = {row}.id AND b.overview_factor = 1)
            """;

    // The unpadded native tiles partition the source and retain each band's NoData flag.
    // Aggregate all valid cells together so the variance includes differences between blocks.
    public string NativeBandStatistics(string row, string band)
        => $"""
            (SELECT ST_SummaryStatsAgg(b.rast, {band}, TRUE)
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
        => Window(row, geometry, OverviewLevel("1"));

    // Restrict direct reads to pixel interiors. On decimal grids, using a different tile
    // origin than the scalar window can change rounding even at an internal pixel edge.
    public string NativeBlockIds(string row, string? point = null)
    {
        var filter = point is null ? "" : $"AND b.extent && ST_SetSRID(ST_Expand({point}, {Margin} * {CellSize(row)}), 0)";
        var window = $"""
            ARRAY(SELECT b.id FROM {_blocksTable} b
                  WHERE b.raster_data_id = {row}.id AND b.overview_factor = 1 {filter}
                  ORDER BY b.id)
            """;
        if (point is null)
        {
            return window;
        }

        var column = $"((ST_X({point}) - {row}.upper_left_x) / {row}.scale_x)";
        var line = $"((ST_Y({point}) - {row}.upper_left_y) / {row}.scale_y)";
        return $"""
            COALESCE(
                CASE WHEN {row}.scale_x > 0 AND {row}.scale_y < 0 AND {row}.skew_x = 0 AND {row}.skew_y = 0
                     AND abs({column} - round({column})) > 0.25
                     AND abs({line} - round({line})) > 0.25
                     THEN (SELECT ARRAY[b.id] FROM {_blocksTable} b
                           WHERE b.raster_data_id = {row}.id AND b.overview_factor = 1
                             AND ST_ContainsProperly(b.extent, ST_Expand(ST_SetSRID({point}, 0),
                                 {row}.scale_x / 4, -{row}.scale_y / 4))
                           LIMIT 1) END,
                {window})
            """;
    }

    // Materialize once per set of blocks so ST_Value can reuse the pixels for every point and band.
    public string SampleBlocks(string blockIds)
        => $"""
            WITH sampled AS MATERIALIZED (
                SELECT CASE WHEN cardinality({blockIds}) = 1
                            THEN (SELECT {_restoreNoDataFunction}(b.rast, b.band_nodata)
                                  FROM {_blocksTable} b WHERE b.id = {blockIds}[1])
                            ELSE (SELECT {NativePixels} FROM {_blocksTable} b WHERE b.id = ANY({blockIds}))
                       END AS pixels
            )
            SELECT pixels FROM sampled
            """;

    // A framed, nearest-neighbour native TIFF can discard surplus block pixels before union.
    public string NativeExportWindow(string row, string geometry)
        => Window(row, geometry, PreclippedNativeLevel(row));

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
        return Window(row, geometry, OverviewLevel(factor));
    }

    // The level CTE, the block pixels it contributes and the extent whose blocks it reads.
    private sealed record WindowLevel(string Cte, string Pixels, string Halo);

    private static string Margin => WindowMarginCells.ToString(CultureInfo.InvariantCulture);

    private static string CellSize(string row)
        => $"GREATEST(abs({row}.scale_x) + abs({row}.skew_x), abs({row}.scale_y) + abs({row}.skew_y))";

    private static WindowLevel OverviewLevel(string factor)
        => new(
            $"""
            window_level AS (
                SELECT {factor} AS factor, window_request.geom, window_request.cell
                FROM window_request)
            """,
            "b.rast",
            $"ST_Expand(window_level.geom, {Margin} * window_level.cell * window_level.factor)");

    private static WindowLevel PreclippedNativeLevel(string row)
        => new(
            $"""
            window_level AS MATERIALIZED (
                SELECT 1 AS factor, ST_Expand(window_request.geom, {Margin} * window_request.cell) AS halo,
                       {row}.srid = @clipSrid AND
                       abs((ST_XMax(window_request.geom) - ST_XMin(window_request.geom)) / @outputWidth - {row}.scale_x)
                           <= 1e-9 * abs({row}.scale_x) AND
                       abs((ST_YMax(window_request.geom) - ST_YMin(window_request.geom)) / @outputHeight + {row}.scale_y)
                           <= 1e-9 * abs({row}.scale_y) AS native_grid
                FROM window_request)
            """,
            """
            CASE WHEN window_level.native_grid
                AND ST_ScaleX(b.rast) > 0 AND ST_ScaleY(b.rast) < 0
                AND ST_SkewX(b.rast) = 0 AND ST_SkewY(b.rast) = 0
                AND ST_NumBands(b.rast) = 1 AND cardinality(b.band_nodata) = 1
                AND b.band_nodata[1] IS NOT NULL AND ST_BandNoDataValue(b.rast,1) = b.band_nodata[1]
                AND ST_BandPixelType(b.rast,1) IN ('8BUI','8BSI','16BUI','16BSI','32BUI','32BSI')
                THEN ST_Clip(b.rast,window_level.halo,TRUE) ELSE b.rast END
            """,
            "window_level.halo");

    private string Window(string row, string geometry, WindowLevel level)
    {
        var rasterSrid = $"{row}.srid";
        var segments = WindowEdgeSegments.ToString(CultureInfo.InvariantCulture);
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
                        {CellSize(row)} AS cell
                 FROM window_densified d
             ),
             {level.Cte}
             SELECT {_restoreNoDataFunction}(ST_Union({level.Pixels}), max(b.band_nodata))
             FROM window_level
             JOIN {_blocksTable} b ON b.raster_data_id = {row}.id AND b.overview_factor = window_level.factor
             WHERE b.extent && ST_SetSRID({level.Halo}, 0))
            """;
    }
}
