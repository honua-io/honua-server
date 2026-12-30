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
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT insert_raster_data({LayerId}, 'mercator-world', ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 1000000, 500000, -500000, 0, 0, 3857), '8BUI'::text, 150, 0));"),
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [-180d, -90d, 180d, 90d],
                    BoundingBoxCrs = 4326,
                    Crs = null,
                    Width = 8,
                    Height = 8,
                    Format = RasterFormat.PNG
                });

            result.Data.Should().NotBeEmpty();
            result.Srid.Should().Be(3857);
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
}
