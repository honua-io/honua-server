// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    [IntegrationTest]
    public async Task ImportAsync_GlobalRasterWithDefaultZoomLevels_CompletesWithinStatementTimeoutAndWarnsOnSkippedZooms()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateGlobalGeoTiffFileAsync();
        await using var timedDataSource = CreateTimedDataSource();
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            var result = await CreateService(schemaName, timedDataSource).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "global-default-zooms",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                Srid = 4326
            });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.RasterId.Should().BeGreaterThan(0);
            result.TilesGenerated.Should().BeGreaterThan(0);
            result.Warnings.Should().Contain(warning =>
                warning.Contains("zoom", StringComparison.OrdinalIgnoreCase) &&
                warning.Contains("skip", StringComparison.OrdinalIgnoreCase));
            (await CountTilesAsync(schemaName, result.RasterId!.Value)).Should().Be(result.TilesGenerated);
            var generatedZooms = await GetGeneratedZoomLevelsAsync(schemaName, result.RasterId!.Value);
            generatedZooms.Should().Contain(0);
            generatedZooms.Should().NotContain(8);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private NpgsqlDataSource CreateTimedDataSource() =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            CommandTimeout = 30,
            Options = "-c statement_timeout=30000"
        }.ConnectionString);

    private async Task<List<int>> GetGeneratedZoomLevelsAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT zoom_level FROM raster_tiles WHERE raster_data_id = @id ORDER BY zoom_level;";
        command.Parameters.AddWithValue("id", rasterId);
        await using var reader = await command.ExecuteReaderAsync();
        var generatedZooms = new List<int>();
        while (await reader.ReadAsync())
        {
            generatedZooms.Add(reader.GetInt32(0));
        }

        return generatedZooms;
    }

    private async Task<string> CreateGlobalGeoTiffFileAsync()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(
                    ST_MakeEmptyRaster(8, 4, -180, 85, 45, -42.5, 0, 0, 4326),
                    '8BUI'::text, 42, NULL),
                'GTiff'
            );
            """;

        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-global-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, bytes);
        return filePath;
    }
}
