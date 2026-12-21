// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    [IntegrationTheory]
    [InlineData("YES", 6)]
    [InlineData("NO", 2)]
    public async Task ImportAsync_FourBandRgbGeoTiff_DrawsFourthBandAsAlphaOnlyWhenTheFileDeclaresIt(
        string alphaOption, int expectedPngColorType)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateFourBandRgbGeoTiffFileAsync(alphaOption);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);

            var importResult = await CreateService(schemaName).ImportAsync(new RasterImportRequest
            {
                LayerId = LayerId,
                Name = "four-band",
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Format = SupportedRasterFormat.GeoTiff,
                Srid = 4326,
                TileZoomLevels = [0]
            });

            importResult.Success.Should().BeTrue(importResult.ErrorMessage);
            importResult.TilesGenerated.Should().BeGreaterThan(0);
            (await ReadSeededTileAsync(schemaName))[25].Should().Be((byte)expectedPngColorType);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<byte[]> ReadSeededTileAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT tile_data FROM raster_tiles WHERE zoom_level = 0";
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private async Task<string> CreateFourBandRgbGeoTiffFileAsync(string alphaOption)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(
                    ST_MakeEmptyRaster(64, 64, -160, 80, 5, -2.5, 0, 0, 4326),
                    ARRAY(SELECT ROW(NULL, '8BUI', n * 40, NULL)::addbandarg FROM generate_series(1, 4) n ORDER BY n)),
                'GTiff', ARRAY['PHOTOMETRIC=RGB', 'ALPHA=' || @alphaOption]);
            """;
        command.Parameters.AddWithValue("alphaOption", alphaOption);
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-four-band-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, (byte[])(await command.ExecuteScalarAsync())!);
        return filePath;
    }
}
