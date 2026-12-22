// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    // A lower bound, from the stored georeference alone, on the pixels of the mosaic clipped to the AOI.
    // It reads no blocks, so an AOI far over a pixel budget is refused before ST_Clip and ST_Union run.
    // Rasters without bands have no blocks and add nothing to the mosaic.
    private async Task<(long PixelCount, int BandCount)> ReadMinimumAoiPixelCountAsync(
        DbConnection connection,
        (int LayerId, long[] RasterIds, byte[] ClipGeometry, int? ClipSrid) aoi,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = MinimumAoiPixelCountSql(aoi.ClipSrid);
        AddParameter(command, "@layerId", aoi.LayerId);
        AddParameter(command, "@rasterIds", aoi.RasterIds);
        AddClipParameters(command, aoi.ClipGeometry, aoi.ClipSrid, bands: null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    private string MinimumAoiPixelCountSql(int? clipSrid)
        => $"""
            WITH clipped AS (
                SELECT ST_ClipByBox2D({AoiGeometry(clipSrid)}, Box2D(rd.envelope)) AS shape,
                       abs(rd.scale_x) AS cell_width,
                       abs(rd.scale_y) AS cell_height,
                       rd.band_count
                FROM {_rasterDataTable} rd
                WHERE rd.layer_id = @layerId AND rd.id = ANY(@rasterIds)
                  AND rd.skew_x = 0 AND rd.skew_y = 0
                  AND rd.band_count > 0
            ),
            mosaic AS (
                SELECT ST_Extent(shape) AS extent,
                       max(cell_width) AS cell_width, max(cell_height) AS cell_height,
                       max(band_count) AS band_count
                FROM clipped
                WHERE NOT ST_IsEmpty(shape)
            )
            SELECT COALESCE(
                floor((ST_XMax(extent) - ST_XMin(extent)) / NULLIF(cell_width, 0))
                * floor((ST_YMax(extent) - ST_YMin(extent)) / NULLIF(cell_height, 0)), 0)::bigint,
                COALESCE(band_count, 0)::int
            FROM mosaic
            """;
}
