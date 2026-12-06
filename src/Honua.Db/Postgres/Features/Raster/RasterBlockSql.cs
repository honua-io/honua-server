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

    // A reprojected edge still bows between its densified vertices; this share of the reprojected
    // window's size covers that bow, so independently reprojected points never fall outside it.
    private const double ReprojectedWindowSlack = 0.01;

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

    private string Window(string row, string geometry, string factor)
    {
        var rasterSrid = $"ST_SRID({row}.raster)";
        var margin = WindowMarginCells.ToString(CultureInfo.InvariantCulture);
        var segments = WindowEdgeSegments.ToString(CultureInfo.InvariantCulture);
        var slack = ReprojectedWindowSlack.ToString(CultureInfo.InvariantCulture);
        return $"""
            (WITH window_envelope AS (
                 SELECT ST_Envelope({geometry}) AS geom
             ),
             window_densified AS (
                 SELECT ST_Segmentize(s.geom,
                            GREATEST(ST_XMax(s.geom) - ST_XMin(s.geom), ST_YMax(s.geom) - ST_YMin(s.geom), 1e-9) / {segments}) AS geom
                 FROM window_envelope s
             ),
             window_projected AS (
                 SELECT ST_Envelope(CASE WHEN p.reprojected THEN ST_Transform(d.geom, {rasterSrid})
                                         ELSE ST_SetSRID(d.geom, {rasterSrid}) END) AS geom,
                        p.reprojected
                 FROM window_densified d
                 CROSS JOIN LATERAL (SELECT ST_SRID(d.geom) NOT IN (0, {rasterSrid}) AND {rasterSrid} <> 0 AS reprojected) AS p
             ),
             window_request AS (
                 SELECT w.geom,
                        CASE WHEN w.reprojected
                             THEN {slack} * GREATEST(ST_XMax(w.geom) - ST_XMin(w.geom), ST_YMax(w.geom) - ST_YMin(w.geom))
                             ELSE 0 END AS slack,
                        GREATEST(abs(ST_ScaleX({row}.raster)) + abs(ST_SkewX({row}.raster)),
                                 abs(ST_ScaleY({row}.raster)) + abs(ST_SkewY({row}.raster))) AS cell
                 FROM window_projected w
             ),
             window_level AS (
                 SELECT {factor} AS factor, window_request.geom, window_request.cell, window_request.slack
                 FROM window_request
             )
             SELECT {_restoreNoDataFunction}(ST_Union(b.rast), max(b.band_nodata))
             FROM window_level
             JOIN {_blocksTable} b ON b.raster_data_id = {row}.id AND b.overview_factor = window_level.factor
             WHERE b.extent && ST_SetSRID(ST_Expand(window_level.geom, {margin} * window_level.cell * window_level.factor + window_level.slack), 0))
            """;
    }
}
