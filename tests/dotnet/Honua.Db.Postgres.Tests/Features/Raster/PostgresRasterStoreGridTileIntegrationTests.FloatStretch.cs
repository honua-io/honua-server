// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    [IntegrationTheory]
    [InlineData(RasterFormat.PNG, 255d, 1d)]
    [InlineData(RasterFormat.TIFF, 0.9d, 0.0001d)]
    public async Task GetImageTileAsync_FloatZeroToOne_StretchesPicturesAndKeepsGeoTiffValues(
        RasterFormat format, double expectedMaximum, double tolerance)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            var rasterId = await InsertFloatUnitRangeRasterAsync(connection);
            var window = new RasterTileWindow
            {
                MinX = 1000,
                MinY = 1000,
                MaxX = 3000,
                MaxY = 3000,
                Srid = 3857,
                TileWidth = 2,
                TileHeight = 2
            };

            var tile = await CreateStore(schemaName).GetImageTileAsync(LayerId, rasterId, window, format);
            tile.Should().NotBeNull();

            var (minCorner, maxCorner) = await ReadCornerPixelValuesAsync(connection, tile!.Value.Data);
            minCorner.Should().Be(0d);
            maxCorner.Should().BeApproximately(expectedMaximum, tolerance);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static async Task<long> InsertFloatUnitRangeRasterAsync(NpgsqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId, 'float-unit-range',
                ST_SetValues(
                    ST_AddBand(ST_MakeEmptyRaster(2, 2, 1000, 3000, 1000, -1000, 0, 0, 3857), '32BF'::text, 0, NULL),
                    1, 1, 1, ARRAY[[0.0, 0.3], [0.6, 0.9]]::double precision[][]));
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(double MinCorner, double MaxCorner)> ReadCornerPixelValuesAsync(
        NpgsqlConnection connection,
        byte[] image)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_Value(rast, 1, 1, 1, FALSE), ST_Value(rast, 1, 2, 2, FALSE)
            FROM (SELECT ST_FromGDALRaster(@image) AS rast) decoded;
            """;
        command.Parameters.AddWithValue("image", image);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1));
    }
}
