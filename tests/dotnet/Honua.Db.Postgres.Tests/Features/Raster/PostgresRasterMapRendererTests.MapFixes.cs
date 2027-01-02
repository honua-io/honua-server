// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterMapRendererTests
{
    [IntegrationTheory]
    [InlineData("32BF", 123.5)]
    [InlineData("16BSI", -42.0)]
    public async Task RenderCollectionMapAsync_GtiffWithQualityOnNonEightBitRaster_SucceedsWithoutJpegCompression(
        string pixelType,
        double pixelValue)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT insert_raster_data({LayerId}, 'non8-{pixelType}', ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '{pixelType}'::text, {pixelValue}, NULL));"),
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [0d, 0d, 1d, 1d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 1,
                    Height = 1,
                    Format = RasterFormat.TIFF,
                    Quality = 80
                });

            result.Data.Should().NotBeEmpty();
            result.ContentType.Should().Be("image/tiff");
            (await ReadTopLeftPixelAsync(schemaName, result.Data)).Should().BeApproximately(pixelValue, 0.01);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_PolarGeographicBboxOverWebMercatorRaster_Succeeds()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync(
                $"SELECT insert_raster_data({LayerId}, 'mercator-world', ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 10000000, 5000000, -5000000, 0, 0, 3857), '8BUI'::text, 150, 0));",
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest { BoundingBox = [-180d, -90d, 180d, 90d], BoundingBoxCrs = 4326, Width = 8, Height = 8, Format = RasterFormat.PNG });

            result.Data.Should().NotBeEmpty();
            result.Srid.Should().Be(3857);
            AssertWebMercatorWorldExtent(result.Extent);
            (await ReadBandOnePixelAsync(schemaName, result.Data, (5, 3))).Should().Be(150d);
            (await ReadBandOnePixelAsync(schemaName, result.Data, (1, 8)) is null or 0d).Should().BeTrue();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static void AssertWebMercatorWorldExtent(RasterExtent? extent)
    {
        extent.Should().NotBeNull();
        var value = extent!.Value;
        value.XMin.Should().BeApproximately(-20037508.342789244, 1.0);
        value.XMax.Should().BeApproximately(20037508.342789244, 1.0);
        value.YMin.Should().BeApproximately(-20037508.342789244, 1.0);
        value.YMax.Should().BeApproximately(20037508.342789244, 1.0);
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WideWorldSpanningGeographicBboxOverUtm16NRaster_Succeeds()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT insert_raster_data({LayerId}, 'utm16n-zone', ST_AddBand(ST_MakeEmptyRaster(4, 4, 400000, 4800000, 50000, -50000, 0, 0, 32616), '8BUI'::text, 180, 0));"),
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [-180d, -60d, -20d, 75d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 128,
                    Height = 128,
                    Format = RasterFormat.TIFF
                });

            result.Data.Should().NotBeEmpty();
            result.Srid.Should().Be(4326);
            (await ReadMaxBandValueAsync(schemaName, result.Data)).Should().Be(180d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WideGeographicBboxOverUtmRasterWithExplicitCrs_PreservesSouthernEdgePixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT insert_raster_data({LayerId}, 'utm32n-strip', ST_AddBand(ST_MakeEmptyRaster(260, 160, 240000, 5240000, 2000, -2000, 0, 0, 32632), '8BUI'::text, 200, 0));"),
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [6d, 45d, 12d, 47d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 64,
                    Height = 64,
                    Format = RasterFormat.TIFF
                });

            result.Data.Should().NotBeEmpty();
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ST_Value(ST_FromGDALRaster(@data), 1, 32, 64)";
            command.Parameters.AddWithValue("data", result.Data);
            var southernMidpoint = await command.ExecuteScalarAsync();
            southernMidpoint.Should().NotBeNull().And.NotBe(DBNull.Value);
            Convert.ToDouble(southernMidpoint, CultureInfo.InvariantCulture).Should().Be(200d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderDatasetMapAsync_WithDatetimeAndDifferentLayerAcquisitions_RendersAllLayers()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var layerA = LayerId;
            var layerB = LayerId + 1;
            await SeedTwoLayerAcquisitionsAsync(schemaName, layerA, layerB);

            var result = await CreateRenderer(schemaName).RenderDatasetMapAsync(
                [layerA, layerB],
                new MapRenderRequest
                {
                    BoundingBox = [0d, 0d, 2d, 1d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 2,
                    Height = 1,
                    Format = RasterFormat.TIFF,
                    DateTime = DateTimeOffset.Parse("2024-04-01T00:00:00Z", CultureInfo.InvariantCulture)
                });

            result.Data.Should().NotBeEmpty();
            var (left, right) = await ReadTwoByOnePixelsAsync(schemaName, result.Data);
            left.Should().Be(111d, "layer A's latest acquisition before datetime must be included");
            right.Should().Be(222d, "layer B's latest acquisition before datetime must be included");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task SeedTwoLayerAcquisitionsAsync(string schemaName, int layerA, int layerB)
    {
        await InsertRasterAsync(
            schemaName, "layer-a-older", DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture),
            55, layerId: layerA, upperLeftX: 0, upperLeftY: 1);
        await InsertRasterAsync(
            schemaName, "layer-a-feb", DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture),
            111, layerId: layerA, upperLeftX: 0, upperLeftY: 1);
        await InsertRasterAsync(
            schemaName, "layer-b-mar", DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
            222, layerId: layerB, upperLeftX: 1, upperLeftY: 1);
        await InsertRasterAsync(
            schemaName, "layer-b-future", DateTimeOffset.Parse("2024-05-01T00:00:00Z", CultureInfo.InvariantCulture),
            99, layerId: layerB, upperLeftX: 1, upperLeftY: 1);
    }

    private async Task<(double? Left, double? Right)> ReadTwoByOnePixelsAsync(string schemaName, byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_Value(rast, 1, 1, 1), ST_Value(rast, 1, 2, 1)
            FROM r
            """;
        command.Parameters.AddWithValue("data", data);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.IsDBNull(1) ? null : reader.GetDouble(1));
    }

    private async Task<double?> ReadBandOnePixelAsync(string schemaName, byte[] data, (int Col, int Row) pixel)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_Value(ST_FromGDALRaster(@data), 1, @col, @row)";
        command.Parameters.AddWithValue("data", data);
        command.Parameters.AddWithValue("col", pixel.Col);
        command.Parameters.AddWithValue("row", pixel.Row);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private async Task<double?> ReadMaxBandValueAsync(string schemaName, byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (ST_SummaryStats(ST_FromGDALRaster(@data), 1, TRUE)).max";
        command.Parameters.AddWithValue("data", data);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }
}
