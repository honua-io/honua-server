// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    [IntegrationTest]
    public async Task GetImageTileAsync_FloatZeroToOne_StretchesToFullGreyscale()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT insert_raster_data(
                    @layerId, 'float-unit-range',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 2, 1000, 3000, 1000, -1000, 0, 0, 3857), '32BF'::text, 0, NULL),
                        1, 1, 1, ARRAY[[0.0, 0.3], [0.6, 0.9]]::double precision[][]));
                """;
            command.Parameters.AddWithValue("layerId", LayerId);
            var rasterId = (long)(await command.ExecuteScalarAsync())!;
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

            var tile = await CreateStore(schemaName).GetImageTileAsync(LayerId, rasterId, window, RasterFormat.PNG);
            tile.Should().NotBeNull();

            command.Parameters.Clear();
            command.CommandText = """
                SELECT ST_Value(rast, 1, 1, 1, FALSE), ST_Value(rast, 1, 2, 2, FALSE)
                FROM (SELECT ST_FromGDALRaster(@png) AS rast) image;
                """;
            command.Parameters.AddWithValue("png", tile!.Value.Data);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetDouble(0).Should().Be(0d);
            reader.GetDouble(1).Should().BeApproximately(255d, 1d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
