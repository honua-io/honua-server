// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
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
        var filePath = await CreateGlobalGeoTiffFileAsync(width: 2048, height: 1024);
        await using var timedDataSource = CreateTimedDataSource(statementTimeoutMs: 30000);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            var stopwatch = Stopwatch.StartNew();
            var result = await CreateService(schemaName, timedDataSource).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "global-default-zooms",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                Srid = 4326
            });
            stopwatch.Stop();

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.RasterId.Should().BeGreaterThan(0);
            result.TilesGenerated.Should().Be(341);
            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
            result.Warnings.Should().Contain(warning =>
                warning.Contains("5, 6, 7, 8", StringComparison.Ordinal) &&
                warning.Contains("512", StringComparison.Ordinal) &&
                warning.Contains("on demand", StringComparison.OrdinalIgnoreCase));
            (await CountTilesAsync(schemaName, result.RasterId!.Value)).Should().Be(341);
            var generatedZooms = await GetGeneratedZoomLevelsAsync(schemaName, result.RasterId!.Value);
            generatedZooms.Should().Equal([0, 1, 2, 3, 4]);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportAsync_CumulativeTileCapAndOutOfRangeZooms_StopsBeforeCapAndWarns()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateRegionalGeoTiffFileAsync(new GeoBounds { MinLon = 0.01, MaxLon = 7.0, MinLat = 0.01, MaxLat = 7.0 });
        await using var timedDataSource = CreateTimedDataSource(statementTimeoutMs: 180000);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            var result = await CreateService(schemaName, timedDataSource).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "regional-cumulative-cap",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                Srid = 4326,
                TileZoomLevels = [-1, 6, 7, 8, 9, 10, 25]
            });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.TilesGenerated.Should().BeLessThanOrEqualTo(512);
            result.TilesGenerated.Should().BeGreaterThan(100);
            var generatedZooms = await GetGeneratedZoomLevelsAsync(schemaName, result.RasterId!.Value);
            generatedZooms.Should().Equal([6, 7, 8, 9]);
            result.Warnings.Should().Contain(warning =>
                warning.Contains("10", StringComparison.Ordinal) &&
                warning.Contains("512", StringComparison.Ordinal));
            result.Warnings.Should().Contain(warning =>
                warning.Contains("-1, 25", StringComparison.Ordinal) &&
                warning.Contains("out-of-range", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private NpgsqlDataSource CreateTimedDataSource(int statementTimeoutMs) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            CommandTimeout = 30,
            Options = $"-c statement_timeout={statementTimeoutMs}"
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

    private async Task<string> CreateGlobalGeoTiffFileAsync(int width, int height)
    {
        var scaleX = 360.0 / width;
        var scaleY = -170.0 / height;
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(
                    ST_MakeEmptyRaster(@width, @height, -180, 85, @scaleX, @scaleY, 0, 0, 4326),
                    '8BUI'::text, 42, NULL),
                'GTiff',
                ARRAY['COMPRESS=DEFLATE']
            );
            """;
        command.Parameters.AddWithValue("width", width);
        command.Parameters.AddWithValue("height", height);
        command.Parameters.AddWithValue("scaleX", scaleX);
        command.Parameters.AddWithValue("scaleY", scaleY);

        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-global-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, bytes);
        return filePath;
    }

    private readonly record struct GeoBounds
    {
        public required double MinLon { get; init; }
        public required double MaxLon { get; init; }
        public required double MinLat { get; init; }
        public required double MaxLat { get; init; }
    }

    private async Task<string> CreateRegionalGeoTiffFileAsync(GeoBounds bounds)
    {
        var scaleX = (bounds.MaxLon - bounds.MinLon) / 8.0;
        var scaleY = -(bounds.MaxLat - bounds.MinLat) / 8.0;
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(
                    ST_MakeEmptyRaster(8, 8, @minLon, @maxLat, @scaleX, @scaleY, 0, 0, 4326),
                    '8BUI'::text, 42, NULL),
                'GTiff'
            );
            """;
        command.Parameters.AddWithValue("minLon", bounds.MinLon);
        command.Parameters.AddWithValue("maxLat", bounds.MaxLat);
        command.Parameters.AddWithValue("scaleX", scaleX);
        command.Parameters.AddWithValue("scaleY", scaleY);

        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-regional-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, bytes);
        return filePath;
    }
}
