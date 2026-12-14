// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    [IntegrationTheory]
    [InlineData(-9999d)]
    [InlineData(null)]
    public async Task ImportAsync_MultiBlockStatistics_MatchFullRasterWithoutReassembly(double? noData)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = Path.Join(Path.GetTempPath(), $"honua-stats-{Guid.NewGuid():N}.tif");
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            var data = await PrepareStatisticsInputAsync(connection, noData);
            await File.WriteAllBytesAsync(filePath, data);
            var result = await CreateService(schemaName).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "multiblock-statistics",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                TileZoomLevels = []
            });
            result.Success.Should().BeTrue(result.ErrorMessage);

            await AssertImportedStatisticsAsync(connection, result.RasterId!.Value, data);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static async Task<byte[]> PrepareStatisticsInputAsync(NpgsqlConnection connection, double? noData)
    {
        await using var command = connection.CreateCommand();
        // Record the actual INSERT without depending on a wall-clock performance threshold.
        command.CommandText = "ALTER TABLE raster_statistics ADD COLUMN computation text DEFAULT current_query()";
        await command.ExecuteNonQueryAsync();

        // Unequal block sizes and means expose averaging block variances. With declared NoData,
        // bands 2 and 3 have zero and one valid pixel respectively. Otherwise every cell counts.
        command.CommandText = """
            WITH source AS (
                SELECT ST_AddBand(ST_AddBand(ST_AddBand(
                    ST_MakeEmptyRaster(259, 257, 1000, 3000, 1, -1, 0, 0, 3857),
                    '32BF'::text, 0, @nd), '32BF'::text, -9999, @nd), '32BF'::text, -9999, @nd) AS rast
            )
            SELECT ST_AsGDALRaster(ST_SetValue(ST_SetValue(ST_SetValue(
                ST_SetValues(rast, 1, 257, 1, 3, 257, 120::double precision),
                1, 259, 257, -40.5), 1, 1, 1, COALESCE(@nd, 0)), 3, 258, 257, 7.5), 'GTiff')
            FROM source
            """;
        command.Parameters.AddWithValue("nd", NpgsqlDbType.Double, noData.HasValue ? noData.Value : DBNull.Value);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertImportedStatisticsAsync(NpgsqlConnection connection, long rasterId, byte[] data)
    {
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("id", rasterId);
        command.Parameters.AddWithValue("data", data);
        command.CommandText = """
            WITH source AS MATERIALIZED (SELECT ST_FromGDALRaster(@data) AS rast),
            reference AS MATERIALIZED (
                SELECT band_number, ST_SummaryStats(rast, band_number) AS stats
                FROM source CROSS JOIN generate_series(1, 3) AS g(band_number)
            )
            SELECT band_number, min_value IS NOT DISTINCT FROM (stats).min,
                   max_value IS NOT DISTINCT FROM (stats).max,
                   COALESCE(abs(mean_value - (stats).mean) < 1e-8, mean_value IS NULL AND (stats).mean IS NULL),
                   COALESCE(abs(std_dev - (stats).stddev) < 1e-8, std_dev IS NULL AND (stats).stddev IS NULL),
                   valid_pixel_count = (stats).count, nodata_pixel_count = 259 * 257 - (stats).count, computation
            FROM raster_statistics LEFT JOIN reference USING (band_number)
            WHERE raster_data_id = @id ORDER BY band_number
            """;
        await using var reader = await command.ExecuteReaderAsync();
        for (var band = 1; band <= 3; band++)
        {
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt32(0).Should().Be(band);
            reader.GetBoolean(1).Should().BeTrue($"band {band} minimum should match");
            reader.GetBoolean(2).Should().BeTrue($"band {band} maximum should match");
            reader.GetBoolean(3).Should().BeTrue($"band {band} mean should match");
            reader.GetBoolean(4).Should().BeTrue($"band {band} standard deviation should match");
            reader.GetBoolean(5).Should().BeTrue($"band {band} valid count should match");
            reader.GetBoolean(6).Should().BeTrue($"band {band} NoData count should match");
            reader.GetString(7).Should().NotContainEquivalentOf("ST_Union(");
        }
        (await reader.ReadAsync()).Should().BeFalse();
    }
}
