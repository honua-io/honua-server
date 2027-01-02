// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    [IntegrationTest]
    public async Task ImportAsync_FloatZeroToOne_SeedsTilesStretchedToFullGreyscale()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = Path.Join(Path.GetTempPath(), $"honua-float-tile-{Guid.NewGuid():N}.tif");
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await WriteFloatUnitRangeGeoTiffAsync(connection, filePath);

            var importResult = await CreateService(schemaName).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "float-unit-range",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                Srid = 4326,
                TileZoomLevels = [0]
            });

            importResult.Success.Should().BeTrue(importResult.ErrorMessage);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT (ST_SummaryStats(ST_FromGDALRaster(@png), 1, FALSE)).max;";
            command.Parameters.AddWithValue("png", await ReadSeededTileAsync(schemaName));
            ((double)(await command.ExecuteScalarAsync())!).Should().Be(255d);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static async Task WriteFloatUnitRangeGeoTiffAsync(NpgsqlConnection connection, string filePath)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_MapAlgebra(
                    ST_AddBand(ST_MakeEmptyRaster(64, 64, -160, 80, 5, -2.5, 0, 0, 4326), '32BF'::text, 0, NULL),
                    1, '32BF', '([rast.x] - 1) / 70.0'),
                'GTiff');
            """;
        await File.WriteAllBytesAsync(filePath, (byte[])(await command.ExecuteScalarAsync())!);
    }
}
