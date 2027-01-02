// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed partial class PostgresRasterStoreDisplayMaskTests(PostgresFixture fixture)
{
    private const int LayerId = 9016;

    [IntegrationTheory]
    [InlineData("8BUI")]
    [InlineData("16BUI")]
    public async Task ExportMosaicAsync_WithCoverClipExtentAndNullNoData_PreservesValidBlackOpaque(string pixelType)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var grid = ($"'{pixelType}'::text, 0, NULL", "ARRAY[ARRAY[0.0, 200.0], ARRAY[100.0, 200.0]]::double precision[][]");
            long[] rasterIds =
            [
                await InsertGridRasterAsync(schemaName, $"mosaic-null-nd-1-{pixelType}", grid),
                await InsertGridRasterAsync(schemaName, $"mosaic-null-nd-2-{pixelType}", grid)
            ];

            var exported = await CreateStore(schemaName).ExportMosaicAsync(
                LayerId,
                rasterIds,
                RasterMergeStrategy.Newest,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.PNG,
                    ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((0, 0, 2, 2)), Srid = 4326 },
                    CoverClipExtent = true,
                    OutputWidth = 2,
                    OutputHeight = 2
                });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(1, 1, 1), (2, 1, 1)]);
            bands.NumBands.Should().Be(2, "framed gray PNG must carry an explicit alpha band");
            bands.Values[0].Should().Be(0d, "valid zero must stay black");
            bands.Values[1].Should().Be(255d, "valid zero must stay opaque");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_StretchedPngWithNoDataZero_KeepsMinimumOpaqueAndNoDataTransparent()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                "stretched-nodata-zero",
                ("'16BUI'::text, 0, 0", "ARRAY[ARRAY[10, 0], ARRAY[200, 100]]::double precision[][]"));

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.PNG,
                    Stretch = new RasterStretch { StretchType = RasterStretchType.MinMax }
                });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            bands.NumBands.Should().Be(2);
            bands.Values[0].Should().Be(0d, "minimum valid sample maps to black");
            bands.Values[1].Should().Be(255d, "minimum valid sample must remain opaque");
            bands.Values[2].Should().Be(0d, "NoData sample must remain transparent");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI")]
    [InlineData("32BF")]
    public async Task ExportMosaicAsync_SignedOrFloatInsideByteRangeWithNoData_DrawsNoDataTransparent(string pixelType)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var grid = ($"'{pixelType}'::text, 0, -9999", "ARRAY[ARRAY[0, -9999], ARRAY[128, 255]]::double precision[][]");
            long[] rasterIds =
            [
                await InsertGridRasterAsync(schemaName, $"mosaic-signed-1-{pixelType}", grid),
                await InsertGridRasterAsync(schemaName, $"mosaic-signed-2-{pixelType}", grid)
            ];

            var exported = await CreateStore(schemaName).ExportMosaicAsync(
                LayerId,
                rasterIds,
                RasterMergeStrategy.Newest,
                new RasterQuery { OutputFormat = RasterFormat.PNG });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            bands.NumBands.Should().Be(2);
            bands.Values[0].Should().Be(0d);
            bands.Values[1].Should().Be(255d, "valid zero must stay opaque");
            bands.Values[2].Should().Be(0d, "NoData -9999 must be transparent instead of opaque black");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI", 40d)]
    [InlineData("32BF", 0d)]
    public async Task ExportImageAsync_TwoBandSignedOrFloatInsideByteRangeWithNoData_DrawsGrayWithAlpha(
        string pixelType, double expectedGray)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                $"two-band-signed-{pixelType}",
                ($"ARRAY[ROW(1, '{pixelType}'::text, 0, -9999), ROW(2, '{pixelType}'::text, 50, -9999)]::addbandarg[]",
                "ARRAY[ARRAY[40, -9999], ARRAY[128, 200]]::double precision[][]"));

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId, rasterId, new RasterQuery { OutputFormat = RasterFormat.PNG });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            bands.NumBands.Should().Be(2, "the second data band must not become a colour channel");
            bands.Values.Should().Equal(expectedGray, 255d, 0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task BuildTileDisplayRasterExpression_Unstretched16BitRgb_EncodesEightBitRgbValues()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var (pixelType, numBands, r, g, b) = await EvaluateUnstretched16BitRgbTileAsync(schemaName);
            pixelType.Should().Be("8BUI");
            numBands.Should().Be(3);
            r.Should().Be(200d);
            g.Should().Be(150d);
            b.Should().Be(100d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_StretchedThreeBandPngWithNoDataInBand2And3_DrawsNoDataTransparent()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertThreeBandNoDataRasterAsync(
                schemaName,
                new ThreeBandNoDataGrid
                {
                    Name = "stretched-rgb-band23-nodata",
                    PixelType = "16BUI",
                    Band23NoData = "0",
                    Band1Sql = "ARRAY[ARRAY[100, 1000], ARRAY[2000, 3000]]::double precision[][]",
                    Band2Sql = "ARRAY[ARRAY[100, 0], ARRAY[2000, 3000]]::double precision[][]",
                    Band3Sql = "ARRAY[ARRAY[100, 1000], ARRAY[0, 3000]]::double precision[][]"
                });

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery { OutputFormat = RasterFormat.PNG });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(4, 1, 1), (4, 2, 1), (4, 1, 2), (4, 2, 2)]);
            bands.NumBands.Should().Be(4);
            bands.Values.Should().Equal(255d, 0d, 0d, 255d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_UnstretchedThreeBandSignedPngWithNoDataOnlyInBand2_DrawsNoDataTransparent()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertThreeBandNoDataRasterAsync(
                schemaName,
                new ThreeBandNoDataGrid
                {
                    Name = "unstretched-rgb-band2-nodata",
                    PixelType = "16BSI",
                    Band23NoData = "-9999",
                    Band1Sql = "ARRAY[ARRAY[10, 50], ARRAY[100, 200]]::double precision[][]",
                    Band2Sql = "ARRAY[ARRAY[10, -9999], ARRAY[100, 200]]::double precision[][]",
                    Band3Sql = "ARRAY[ARRAY[10, 50], ARRAY[100, 200]]::double precision[][]"
                });

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery { OutputFormat = RasterFormat.PNG });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(4, 1, 1), (4, 2, 1), (4, 1, 2), (4, 2, 2)]);
            bands.NumBands.Should().Be(4);
            bands.Values.Should().Equal(255d, 0d, 255d, 255d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private sealed class ThreeBandNoDataGrid
    {
        public required string Name { get; init; }

        public required string PixelType { get; init; }

        public required string Band23NoData { get; init; }

        public required string Band1Sql { get; init; }

        public required string Band2Sql { get; init; }

        public required string Band3Sql { get; init; }
    }

    private async Task<long> InsertThreeBandNoDataRasterAsync(string schemaName, ThreeBandNoDataGrid grid)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_SetValues(
                    ST_SetValues(
                        ST_SetValues(
                            ST_AddBand(
                                ST_AddBand(
                                    ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{grid.PixelType}'::text, 0, NULL),
                                    '{grid.PixelType}'::text, 0, {grid.Band23NoData}),
                                '{grid.PixelType}'::text, 0, {grid.Band23NoData}),
                            1, 1, 1, {grid.Band1Sql}),
                        2, 1, 1, {grid.Band2Sql}),
                    3, 1, 1, {grid.Band3Sql}),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", grid.Name);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(int NumBands, double[] Values)> ReadPngBandsAsync(
        string schemaName,
        byte[] png,
        (int Band, int X, int Y)[] samples)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        var projections = samples.Select(s => $"ST_Value(rast, {s.Band}, {s.X}, {s.Y}, FALSE)");
        command.CommandText = $"""
            WITH r AS (SELECT ST_FromGDALRaster(@png) AS rast)
            SELECT ST_NumBands(rast), {string.Join(", ", projections)}
            FROM r
            """;
        command.Parameters.AddWithValue("png", png);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var values = Enumerable.Range(1, samples.Length).Select(reader.GetDouble).ToArray();
        return (reader.GetInt32(0), values);
    }

    private async Task<(string PixelType, int NumBands, double R, double G, double B)> EvaluateUnstretched16BitRgbTileAsync(
        string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        const string grid = "ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326)";
        const string source = """
            ST_SetValues(
                ST_SetValues(
                    ST_SetValues(
                        ST_AddBand(
                            ST_AddBand(
                                ST_AddBand(ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 0, NULL),
                                '16BUI'::text, 0, NULL),
                            '16BUI'::text, 0, NULL),
                        1, 1, 1, ARRAY[ARRAY[200, 100]]::double precision[][]),
                    2, 1, 1, ARRAY[ARRAY[150, 50]]::double precision[][]),
                3, 1, 1, ARRAY[ARRAY[100, 25]]::double precision[][])
            """;
        var displayExpr = PostgresRasterStore.BuildTileDisplayRasterExpression(
            "src.rast", grid, RasterFormat.PNG, stretchBounds: null);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH src AS (SELECT {source} AS rast),
                 png AS (SELECT ST_FromGDALRaster(ST_AsGDALRaster({displayExpr}, 'PNG')) AS rast FROM src)
            SELECT ST_BandPixelType(rast, 1), ST_NumBands(rast),
                   ST_Value(rast, 1, 1, 1), ST_Value(rast, 2, 1, 1), ST_Value(rast, 3, 1, 1)
            FROM png
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetString(0), reader.GetInt32(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4));
    }

    private PostgresRasterStore CreateStore(string schemaName)
        => new(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task<string> CreateIsolatedRasterSchemaAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreDisplayMaskTests));
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {RasterBlockStorage.RasterDataTableDdl}
            CREATE TABLE IF NOT EXISTS raster_statistics (
                id BIGSERIAL PRIMARY KEY,
                raster_data_id BIGINT NOT NULL,
                band_number INTEGER NOT NULL,
                min_value DOUBLE PRECISION,
                max_value DOUBLE PRECISION,
                mean_value DOUBLE PRECISION,
                std_dev DOUBLE PRECISION,
                valid_pixel_count BIGINT,
                nodata_pixel_count BIGINT,
                computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                CONSTRAINT raster_statistics_unique_band UNIQUE (raster_data_id, band_number)
            );
            """;
        await command.ExecuteNonQueryAsync();
        await fixture.InstallRasterBlocksAsync(schemaName);
        return schemaName;
    }

    private async Task<long> InsertGridRasterAsync(
        string schemaName, string name, (string BandSpecSql, string ValuesSql) grid)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_SetValues(
                    ST_AddBand(
                        ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326),
                        {grid.BandSpecSql}),
                    1, 1, 1,
                    {grid.ValuesSql}),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static byte[] CreateEnvelopeWkb((double MinX, double MinY, double MaxX, double MaxY) box)
        => new WKBWriter().Write(new GeometryFactory().CreatePolygon(
        [
            new Coordinate(box.MinX, box.MinY),
            new Coordinate(box.MaxX, box.MinY),
            new Coordinate(box.MaxX, box.MaxY),
            new Coordinate(box.MinX, box.MaxY),
            new Coordinate(box.MinX, box.MinY)
        ]));
}
