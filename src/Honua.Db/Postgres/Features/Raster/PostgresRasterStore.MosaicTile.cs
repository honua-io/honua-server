// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    public async Task<RasterResult?> GetMosaicImageTileAsync(
        RasterMosaicTileRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.RasterIds.Length == 0)
        {
            return null;
        }

        var cols = request.Window?.TileWidth ?? 256;
        var rows = request.Window?.TileHeight ?? 256;
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanMosaicTileAsync(
            new SourceRangeRequest { Connection = connection, LayerId = request.LayerId, RasterIds = request.RasterIds },
            request.Format,
            cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = BuildMosaicTileSql(request, (cols, rows, plan));
        BindMosaicTileParameters(command, request);

        var result = await RasterTileExecution.ExecuteScalarAsync(command, cancellationToken).ConfigureAwait(false);
        if (result is not byte[] data || data.Length == 0)
        {
            return null;
        }

        return new RasterResult
        {
            Data = data,
            ContentType = request.Format.ToContentType(),
            Width = cols,
            Height = rows,
            Srid = request.Window?.Srid ?? 3857
        };
    }

    private string BuildMosaicTileSql(
        RasterMosaicTileRequest request,
        (int Cols, int Rows, MosaicTilePlan Plan) target)
    {
        var options = new RasterMosaicExpressionOptions
        {
            Ordering = request.Ordering,
            AttributeSort = request.AttributeSort,
        };
        var orderingSql = MosaicTileOrderingSql(options);
        var aggregate = RasterMosaicSql.CreateMosaicAggregateExpression(request.MergeStrategy, options);
        var display = BuildTileDisplayRasterExpression(
            target.Plan.TileExpression, "(SELECT rast FROM tile_ref)", request.Format, target.Plan.StretchBounds,
            RecordedAlphaSql.For(_rasterDataTable, "layer_id = @layerId AND id = ANY(@rasterIds)"));
        var source = BuildOrderedMosaicTileSourceSelect(target.Cols, target.Rows, (orderingSql.SourceCols, orderingSql.Joins));
        var header = RasterCorrectedNearestSql.MetadataHeader("original", "(SELECT rast FROM tile_ref)");
        var restored = RasterCorrectedNearestSql.RestoreUndeclaredNoData("rast", "source");
        return $"""
            WITH requested AS (SELECT unnest(@rasterIds) AS raster_id),
            {BuildMosaicTileBoundsCte(request.Window)},
            source AS ({source}),
            metadata_source AS (SELECT {header} AS rast, id, created_at, effective_acquisition{orderingSql.MetaCols} FROM source WHERE rast IS NOT NULL),
            tile_metadata_raw AS (SELECT {aggregate} AS rast FROM metadata_source),
            tile_metadata AS (SELECT {restored} AS rast FROM tile_metadata_raw),
            merged AS (SELECT {aggregate} AS rast FROM source WHERE rast IS NOT NULL)
            SELECT ST_AsGDALRaster({display}, '{target.Plan.TileFormat}'{target.Plan.TileCreationOptions}) AS data
            FROM merged WHERE rast IS NOT NULL
            """;
    }

    private static string BuildMosaicTileBoundsCte(RasterTileWindow? window)
        => window is { } tileWindow
            ? BuildTileWindowCte(tileWindow)
            : """
                tile_bounds AS (
                    SELECT ST_TileEnvelope(@level, @col, @row) AS geom
                ),
                tile_ref AS (
                    SELECT ST_MakeEmptyRaster(
                        256, 256,
                        ST_XMin(tb.geom),
                        ST_YMax(tb.geom),
                        (ST_XMax(tb.geom) - ST_XMin(tb.geom)) / 256.0,
                        -((ST_YMax(tb.geom) - ST_YMin(tb.geom)) / 256.0),
                        0.0, 0.0, 3857
                    ) AS rast
                    FROM tile_bounds tb
                )
                """;

    private static void BindMosaicTileParameters(DbCommand command, RasterMosaicTileRequest request)
    {
        AddParameter(command, "@layerId", request.LayerId);
        AddParameter(command, "@rasterIds", request.RasterIds);
        if (request.Window is { } tileWindow)
        {
            AddTileWindowParameters(command, tileWindow);
            return;
        }

        AddParameter(command, "@level", request.Level);
        AddParameter(command, "@col", request.Col);
        AddParameter(command, "@row", request.Row);
    }

    private (string MetaCols, string SourceCols, string Joins) MosaicTileOrderingSql(RasterMosaicExpressionOptions options)
    {
        if (options.Ordering == RasterMosaicOrdering.Attribute
            && options.AttributeSort is { } sort
            && !string.Equals(sort.Column, "id", StringComparison.OrdinalIgnoreCase))
        {
            return ($", {sort.Column}", $",\n                   rd.{sort.Column} AS {sort.Column}", string.Empty);
        }

        if (options.Ordering == RasterMosaicOrdering.Nadir)
        {
            return (
                ", off_nadir",
                ",\n                   NULLIF(COALESCE(sm.exterior_orientation->>'offNadirAngle', sm.exterior_orientation->>'off_nadir_angle'), '')::double precision AS off_nadir",
                $" LEFT JOIN {_rasterSensorMetadataTable} sm ON sm.raster_data_id = rd.id");
        }

        return (string.Empty, string.Empty, string.Empty);
    }

    private string BuildOrderedMosaicTileSourceSelect(int columns, int rows, (string ExtraCols, string ExtraJoins) ordering)
    {
        var pixels = _blocks.RequestWindow("rd", "tb.geom", new RasterOutputSize(columns, rows));
        return $"""
            SELECT {RasterCorrectedNearestSql.SampleCoverageOverRaster("tile_source.pixels", "tile_ref.rast", "rd.convex_hull")} AS rast,
                   tile_source.pixels AS original,
                   rd.id,
                   rd.created_at,
                   COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition{ordering.ExtraCols}
            FROM {_rasterDataTable} rd{ordering.ExtraJoins}, tile_bounds tb, tile_ref,
                 LATERAL (SELECT {pixels} AS pixels) AS tile_source
            WHERE rd.layer_id = @layerId
              AND rd.id IN (SELECT raster_id FROM requested)
              AND {RasterBlockSql.MeetsWindow("rd", "tb.geom")}
            """;
    }
}
