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
    public sealed class AntimeridianUtmCase
    {
        public required int Epsg { get; init; }
        public required double UpperLeftX { get; init; }
        public required double UpperLeftY { get; init; }
        public required double PixelSize { get; init; }
        public required int ZoomOneRow { get; init; }
        public required int ZoomTwoRow { get; init; }

        public override string ToString() => $"EPSG:{Epsg}@{UpperLeftX},{UpperLeftY}";
    }

    public static TheoryData<AntimeridianUtmCase> AntimeridianUtmCases => new()
    {
        new AntimeridianUtmCase { Epsg = 32660, UpperLeftX = 820000, UpperLeftY = 100000, PixelSize = 100, ZoomOneRow = 0, ZoomTwoRow = 1 },
        new AntimeridianUtmCase { Epsg = 32601, UpperLeftX = 155000, UpperLeftY = 100000, PixelSize = 100, ZoomOneRow = 0, ZoomTwoRow = 1 },
        new AntimeridianUtmCase { Epsg = 32660, UpperLeftX = 700000, UpperLeftY = 5550000, PixelSize = 100, ZoomOneRow = 0, ZoomTwoRow = 1 },
        new AntimeridianUtmCase { Epsg = 32760, UpperLeftX = 800000, UpperLeftY = 8050000, PixelSize = 200, ZoomOneRow = 1, ZoomTwoRow = 2 },
    };

    [IntegrationTheory]
    [MemberData(nameof(AntimeridianUtmCases))]
    public async Task ImportAsync_AntimeridianCrossingUtmGeoTiff_ImportsAndRendersOnlyEdgeTiles(AntimeridianUtmCase utm)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateAntimeridianGeoTiffFileAsync(utm);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);

            var result = await ImportGeoTiffAsync(schemaName, filePath, $"utm-antimeridian-{utm.Epsg}");
            result.Success.Should().BeTrue(result.ErrorMessage);
            result.Srid.Should().Be(utm.Epsg);

            await AssertOnlyEdgeTilesSeededAsync(schemaName, result.RasterId!.Value);
            await DeleteCachedTilesAsync(schemaName, result.RasterId!.Value);
            await AssertDynamicAntimeridianTilesAsync(schemaName, result.RasterId!.Value, utm);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetImageTileAsync_AntimeridianCrossingUtmGeoTiff_ZoomZeroRendersBothEdgesAndEmptyMiddle()
    {
        var wideUtm = new AntimeridianUtmCase
        {
            Epsg = 32660,
            UpperLeftX = 706000,
            UpperLeftY = 256000,
            PixelSize = 1000,
            ZoomOneRow = 0,
            ZoomTwoRow = 1,
        };
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreateAntimeridianGeoTiffFileAsync(wideUtm);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);

            var result = await ImportGeoTiffAsync(schemaName, filePath, "utm-antimeridian-wide");
            result.Success.Should().BeTrue(result.ErrorMessage);

            var rasterId = result.RasterId!.Value;
            await DeleteCachedTilesAsync(schemaName, rasterId);
            await AssertZoomZeroAndWorldEdgesAsync(schemaName, rasterId);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task AssertZoomZeroAndWorldEdgesAsync(string schemaName, long rasterId)
    {
        var store = CreateRasterStore(schemaName);

        var zoomZero = await store.GetImageTileAsync(LayerId, rasterId, 0, 0, 0);
        zoomZero.Should().NotBeNull();
        await AssertBothEdgesRenderedAndMiddleEmptyAsync(zoomZero!.Value.Data);

        var mosaicZoomZero = await store.GetMosaicImageTileAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, 0, 0, 0);
        mosaicZoomZero.Should().NotBeNull();
        await AssertBothEdgesRenderedAndMiddleEmptyAsync(mosaicZoomZero!.Value.Data);

        var crs84World = new RasterTileWindow { MinX = -180, MinY = -90, MaxX = 180, MaxY = 90, Srid = 4326, TileWidth = 256, TileHeight = 128 };
        var crs84Tile = await store.GetImageTileAsync(LayerId, rasterId, crs84World);
        crs84Tile.Should().NotBeNull();
        await AssertBothEdgesRenderedAndMiddleEmptyAsync(crs84Tile!.Value.Data);
    }

    private Task<RasterImportResult> ImportGeoTiffAsync(string schemaName, string filePath, string name)
        => CreateService(schemaName).ImportAsync(new RasterImportRequest
        {
            LayerId = LayerId,
            Name = name,
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            Format = SupportedRasterFormat.GeoTiff,
        });

    private PostgresRasterStore CreateRasterStore(string schemaName)
        => new(
            new FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task AssertOnlyEdgeTilesSeededAsync(string schemaName, long rasterId)
    {
        var zoomTwoColumns = await GetSeededTileColumnsAsync(schemaName, rasterId, zoomLevel: 2);
        zoomTwoColumns.Should().BeEquivalentTo([0, 3], "antimeridian footprint must not span interior tiles");

        var zoomEightColumns = await GetSeededTileColumnsAsync(schemaName, rasterId, zoomLevel: 8);
        zoomEightColumns.Should().Contain(0).And.Contain(255);
        zoomEightColumns.Should().NotContain(128, "Greenwich tile must not be seeded for a 180-degree raster");
    }

    private async Task AssertDynamicAntimeridianTilesAsync(string schemaName, long rasterId, AntimeridianUtmCase utm)
    {
        var store = CreateRasterStore(schemaName);
        (await store.GetImageTileAsync(LayerId, rasterId, 0, 0, 0)).Should().NotBeNull();
        (await store.GetImageTileAsync(LayerId, rasterId, 1, utm.ZoomOneRow, 0)).Should().NotBeNull();
        (await store.GetImageTileAsync(LayerId, rasterId, 1, utm.ZoomOneRow, 1)).Should().NotBeNull();
        (await store.GetImageTileAsync(LayerId, rasterId, 2, utm.ZoomTwoRow, 1)).Should().BeNull();
        (await store.GetImageTileAsync(LayerId, rasterId, 2, utm.ZoomTwoRow, 2)).Should().BeNull();
        (await store.GetMosaicImageTileAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, 0, 0, 0)).Should().NotBeNull();
        (await store.GetMosaicImageTileAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, 1, utm.ZoomOneRow, 0)).Should().NotBeNull();
        (await store.GetMosaicImageTileAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, 1, utm.ZoomOneRow, 1)).Should().NotBeNull();

        var crs84World = new RasterTileWindow { MinX = -180, MinY = -90, MaxX = 180, MaxY = 90, Srid = 4326, TileWidth = 256, TileHeight = 128 };
        (await store.GetImageTileAsync(LayerId, rasterId, crs84World)).Should().NotBeNull();
    }

    private async Task AssertBothEdgesRenderedAndMiddleEmptyAsync(byte[] pngBytes)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH img AS MATERIALIZED (
                SELECT ST_FromGDALRaster(@png) AS rast
            )
            SELECT
                (SELECT count(*) FROM img, generate_series(1, ST_Height(rast)) y
                 WHERE ST_Value(rast, 1, 1, y, FALSE) > 0) AS west_edge_pixels,
                (SELECT count(*) FROM img, generate_series(1, ST_Height(rast)) y
                 WHERE ST_Value(rast, 1, ST_Width(rast), y, FALSE) > 0) AS east_edge_pixels,
                (SELECT count(*) FROM img, generate_series(1, ST_Height(rast)) y
                 WHERE ST_Value(rast, 1, ST_Width(rast) / 2, y, FALSE) > 0) AS middle_pixels;
            """;
        command.Parameters.AddWithValue("png", pngBytes);

        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt64(0).Should().BeGreaterThan(0, "western hemisphere edge of the antimeridian raster should render");
        reader.GetInt64(1).Should().BeGreaterThan(0, "eastern hemisphere edge of the antimeridian raster should render");
        reader.GetInt64(2).Should().Be(0, "interior Greenwich pixels must remain empty");
    }

    private async Task<string> CreateAntimeridianGeoTiffFileAsync(AntimeridianUtmCase utm)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_AsGDALRaster(
                ST_AddBand(ST_MakeEmptyRaster(256, 256, @upperLeftX, @upperLeftY, @pixelSize, -@pixelSize, 0, 0, @epsg), '8BUI'::text, 7, NULL),
                'GTiff');
            """;
        command.Parameters.AddWithValue("upperLeftX", utm.UpperLeftX);
        command.Parameters.AddWithValue("upperLeftY", utm.UpperLeftY);
        command.Parameters.AddWithValue("pixelSize", utm.PixelSize);
        command.Parameters.AddWithValue("epsg", utm.Epsg);

        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-antimeridian-{Guid.NewGuid():N}.tif");
        await File.WriteAllBytesAsync(filePath, bytes);
        return filePath;
    }

    private async Task<int[]> GetSeededTileColumnsAsync(string schemaName, long rasterId, int zoomLevel)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT tile_x
            FROM raster_tiles
            WHERE raster_data_id = @rasterId AND zoom_level = @zoomLevel
            ORDER BY tile_x;
            """;
        command.Parameters.AddWithValue("rasterId", rasterId);
        command.Parameters.AddWithValue("zoomLevel", zoomLevel);

        var columns = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetInt32(0));
        }

        return [.. columns];
    }
}
