// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    public sealed class UtmRasterCase
    {
        public required int Epsg { get; init; }
        public required double UpperLeftX { get; init; }
        public required double UpperLeftY { get; init; }
        public required int ZoomOneColumn { get; init; }

        public override string ToString() => $"EPSG:{Epsg}";
    }

    public static TheoryData<UtmRasterCase> UtmRasterCases => new()
    {
        new UtmRasterCase { Epsg = 26910, UpperLeftX = 500000, UpperLeftY = 4180000, ZoomOneColumn = 0 },
        new UtmRasterCase { Epsg = 32610, UpperLeftX = 550000, UpperLeftY = 4100000, ZoomOneColumn = 0 },
        new UtmRasterCase { Epsg = 32633, UpperLeftX = 500000, UpperLeftY = 5000000, ZoomOneColumn = 1 },
    };

    // A world tile reaches far outside a UTM zone's projection domain; the default import seeds zooms 0..8.
    [IntegrationTheory]
    [MemberData(nameof(UtmRasterCases))]
    public async Task ImportAsync_UtmGeoTiffWithDefaultZoomLevels_ImportsAndRendersWorldTiles(UtmRasterCase rasterCase)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateProjectedGeoTiffFileAsync(rasterCase);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);

            var result = await CreateService(schemaName).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = $"utm-{rasterCase.Epsg}",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
            });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.Srid.Should().Be(rasterCase.Epsg);
            result.TilesGenerated.Should().BeGreaterThanOrEqualTo(9, "every default zoom level covers the raster");

            await DeleteCachedTilesAsync(schemaName, result.RasterId!.Value);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);
            (await store.GetImageTileAsync(LayerId, result.RasterId!.Value, 0, 0, 0)).Should().NotBeNull();
            (await store.GetImageTileAsync(LayerId, result.RasterId!.Value, 1, 0, rasterCase.ZoomOneColumn)).Should().NotBeNull();
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportAsync_LayerDoesNotExist_RefusesNamingTheLayer()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreatePngRasterFileAsync();
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);

            var result = await CreateService(schemaName).ImportAsync(CreateRequest(filePath, srid: 4326));

            result.Success.Should().BeFalse();
            result.FailureKind.Should().Be(RasterImportFailureKind.LayerNotFound);
            result.ErrorMessage.Should().Be($"Layer {LayerId} does not exist.");
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<string> CreateProjectedGeoTiffFileAsync(UtmRasterCase rasterCase)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(ST_MakeEmptyRaster(256, 256, @upperLeftX, @upperLeftY, 10, -10, 0, 0, @epsg), '8BUI'::text, 7, NULL),
                'GTiff');
            """;
        command.Parameters.AddWithValue("upperLeftX", rasterCase.UpperLeftX);
        command.Parameters.AddWithValue("upperLeftY", rasterCase.UpperLeftY);
        command.Parameters.AddWithValue("epsg", rasterCase.Epsg);

        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-utm-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, bytes);
        return filePath;
    }

    private async Task DeleteCachedTilesAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM raster_tiles WHERE raster_data_id = @rasterId;";
        command.Parameters.AddWithValue("rasterId", rasterId);
        await command.ExecuteNonQueryAsync();
    }
}
