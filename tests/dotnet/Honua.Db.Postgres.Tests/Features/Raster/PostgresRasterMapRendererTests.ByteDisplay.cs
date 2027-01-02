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
    [IntegrationTest]
    public async Task RenderCollectionMapAsync_UnstretchedSixteenBitRgb_EncodesEightBitPng()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-rgb",
                """
                ST_AddBand(
                    ST_AddBand(
                        ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 200, NULL),
                        '16BUI'::text, 150, NULL),
                    '16BUI'::text, 100, NULL)
                """),
                [(1, 0, 200), (2, 0, 150), (3, 0, 100)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, SinglePixelRequest(RasterFormat.PNG));

            var (pixelType, numBands, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (3, 1, 1)]);
            pixelType.Should().Be("8BUI");
            numBands.Should().Be(3);
            values.Should().Equal(200d, 150d, 100d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_UnstretchedSixteenBitRgbJpeg_EncodesEightBitJpeg()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-rgb-jpeg",
                """
                ST_AddBand(
                    ST_AddBand(
                        ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 200, NULL),
                        '16BUI'::text, 150, NULL),
                    '16BUI'::text, 100, NULL)
                """),
                [(1, 0, 200), (2, 0, 150), (3, 0, 100)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, SinglePixelRequest(RasterFormat.JPEG));

            var (pixelType, numBands, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (3, 1, 1)]);
            pixelType.Should().Be("8BUI");
            numBands.Should().Be(3);
            values[0].Should().BeApproximately(200d, 5d);
            values[1].Should().BeApproximately(150d, 5d);
            values[2].Should().BeApproximately(100d, 5d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_UnstretchedSixteenBitSingleBand_EncodesEightBitPng()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-gray",
                "ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 200, NULL)"),
                [(1, 0, 200)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, SinglePixelRequest(RasterFormat.PNG));

            var (pixelType, _, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1)]);
            pixelType.Should().Be("8BUI");
            values.Should().Equal(200d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI")]
    [InlineData("32BF")]
    public async Task RenderCollectionMapAsync_SignedOrFloatWithNegativeNoData_EncodesTransparentAlpha(string pixelType)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ($"signed-{pixelType}",
                $"""
                ST_SetValues(
                    ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{pixelType}'::text, 0, -9999),
                    1, 1, 1, ARRAY[ARRAY[0.0, -9999.0], ARRAY[128.0, 255.0]]::double precision[][])
                """),
                [(1, 0, 255)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (encodedType, numBands, values) = await InspectEncodedRasterAsync(
                schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            encodedType.Should().Be("8BUI");
            numBands.Should().Be(2);
            values[0].Should().Be(0d);
            values[1].Should().Be(255d);
            values[2].Should().Be(0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI", 40d)]
    [InlineData("32BF", 0d)]
    public async Task RenderCollectionMapAsync_TwoBandSignedOrFloatWithNegativeNoData_EncodesGrayAlphaNotRgb(
        string pixelType, double expectedGray)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ($"two-band-signed-{pixelType}",
                $"""
                ST_SetValues(
                    ST_AddBand(
                        ST_SetValues(
                            ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{pixelType}'::text, 0, -9999),
                            1, 1, 1, ARRAY[ARRAY[40.0, -9999.0], ARRAY[128.0, 200.0]]::double precision[][]),
                        '{pixelType}'::text, 0, -9999),
                    2, 1, 1, ARRAY[ARRAY[10.0, -9999.0], ARRAY[20.0, 30.0]]::double precision[][])
                """),
                [(1, 40, 200), (2, 10, 30)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (encodedType, numBands, values) = await InspectEncodedRasterAsync(
                schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            encodedType.Should().Be("8BUI");
            numBands.Should().Be(2, "two-band signed/float NoData PNG must emit gray+alpha rather than false-colour RGB");
            values[0].Should().Be(expectedGray);
            values[1].Should().Be(255d);
            values[2].Should().Be(0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_SixteenBitAboveByteRangeWithoutStatistics_PreservesDistinctPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'u16-no-stats',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 0, NULL),
                        1, 1, 1, ARRAY[ARRAY[1000.0, 3000.0]]::double precision[][]));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 2d, 1d],
                BoundingBoxCrs = 4326,
                Crs = 4326,
                Width = 2,
                Height = 1,
                Format = RasterFormat.PNG
            });

            var (encodedType, _, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (1, 2, 1)]);
            encodedType.Should().Be("16BUI");
            values[0].Should().Be(1000d);
            values[1].Should().Be(3000d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_SixteenBitPartlyWithoutStatistics_PreservesDistinctPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-with-stats",
                "ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 150, NULL)"),
                [(1, 0, 200)]);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'u16-older-no-stats',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 1, 1, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 0, NULL),
                        1, 1, 1, ARRAY[ARRAY[1000.0, 3000.0]]::double precision[][]));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 3d, 1d],
                BoundingBoxCrs = 4326,
                Crs = 4326,
                Width = 3,
                Height = 1,
                Format = RasterFormat.PNG
            });

            var (encodedType, _, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (1, 2, 1), (1, 3, 1)]);
            encodedType.Should().Be("16BUI");
            values.Should().Equal(150d, 1000d, 3000d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI")]
    [InlineData("32BF")]
    public async Task RenderCollectionMapAsync_SignedOrFloatNoDataWithoutStatistics_EncodesTransparentAlpha(string pixelType)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'signed-no-stats',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{pixelType}'::text, 0, -9999),
                        1, 1, 1, ARRAY[ARRAY[0.0, -9999.0], ARRAY[128.0, 255.0]]::double precision[][]));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (encodedType, numBands, values) = await InspectEncodedRasterAsync(
                schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            encodedType.Should().Be("8BUI");
            numBands.Should().Be(2);
            values.Should().Equal(0d, 255d, 0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static MapRenderRequest SinglePixelRequest(RasterFormat format) => new()
    {
        BoundingBox = [0d, 0d, 1d, 1d],
        BoundingBoxCrs = 4326,
        Crs = 4326,
        Width = 1,
        Height = 1,
        Format = format
    };

    private static MapRenderRequest TwoByTwoPngRequest() => new()
    {
        BoundingBox = [0d, 0d, 2d, 2d],
        BoundingBoxCrs = 4326,
        Crs = 4326,
        Width = 2,
        Height = 2,
        Format = RasterFormat.PNG
    };

    private async Task SeedRasterWithStatisticsAsync(
        string schemaName,
        (string Name, string RasterSql) raster,
        (int Band, double Min, double Max)[] bandRanges)
    {
        await CreateRasterTableAsync(schemaName);
        await fixture.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS raster_statistics (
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
            """, schemaName);
        var valuesRows = string.Join(", ", bandRanges.Select(range => string.Create(
            CultureInfo.InvariantCulture,
            $"({range.Band}, {range.Min}, {range.Max}, {(range.Min + range.Max) / 2.0}, 0, 1, 0)")));
        await fixture.ExecuteAsync($"""
            WITH ins AS (
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, '{raster.Name}', {raster.RasterSql}) AS id
            )
            INSERT INTO raster_statistics
                (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
            SELECT ins.id, v.band_number, v.min_value, v.max_value, v.mean_value, v.std_dev, v.valid_pixel_count, v.nodata_pixel_count
            FROM ins
            CROSS JOIN (VALUES {valuesRows}) AS v(band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count);
            """, schemaName);
    }

    private async Task<(string PixelType, int NumBands, double[] Values)> InspectEncodedRasterAsync(
        string schemaName,
        byte[] data,
        (int Band, int X, int Y)[] samples)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        var projections = samples.Select(sample => $"ST_Value(rast, {sample.Band}, {sample.X}, {sample.Y}, FALSE)");
        command.CommandText = $"""
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_BandPixelType(rast, 1), ST_NumBands(rast), {string.Join(", ", projections)}
            FROM r
            """;
        command.Parameters.AddWithValue("data", data);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var values = Enumerable.Range(2, samples.Length)
            .Select(i => reader.IsDBNull(i) ? double.NaN : reader.GetDouble(i))
            .ToArray();
        return (reader.GetString(0), reader.GetInt32(1), values);
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_StretchedRgbWithoutNoData_KeepsPixelsWithAZeroBandAndHidesPadding()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-zero-green",
                """
                ST_AddBand(
                    ST_AddBand(
                        ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 1000, NULL),
                        '16BUI'::text, 0, NULL),
                    '16BUI'::text, 500, NULL)
                """),
                [(1, 0, 1000), (2, 0, 1000), (3, 0, 1000)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, PngRequest([0d, 0d, 2d, 1d], 2));

            var (_, numBands, values) = await InspectEncodedRasterAsync(
                schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (4, 1, 1), (4, 2, 1)]);
            numBands.Should().Be(4);
            values.Should().Equal(255d, 0d, 255d, 0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_StretchedRgbWithDeclaredNoDataInOneBand_HidesThatPixel()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("u16-declared-green",
                """
                ST_AddBand(
                    ST_AddBand(
                        ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 1000, NULL),
                        '16BUI'::text, 0, 0),
                    '16BUI'::text, 500, NULL)
                """),
                [(1, 0, 1000), (2, 0, 1000), (3, 0, 1000)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, PngRequest([0d, 0d, 1d, 1d], 1));

            var (_, numBands, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(4, 1, 1)]);
            numBands.Should().Be(4);
            values.Should().Equal(0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_FloatPartlyWithoutStatistics_PreservesDistinctPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("f32-with-stats",
                "ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '32BF'::text, 30, NULL)"),
                [(1, 10, 60)]);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'f32-older-no-stats',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 1, 1, 1, 1, -1, 0, 0, 4326), '32BF'::text, 0, NULL),
                        1, 1, 1, ARRAY[ARRAY[100.0, 200.0]]::double precision[][]));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, PngRequest([0d, 0d, 3d, 1d], 3));

            var (_, _, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 2, 1), (1, 3, 1)]);
            values.Should().Equal(100d, 200d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static MapRenderRequest PngRequest(double[] bounds, int width) => new()
    {
        BoundingBox = bounds,
        BoundingBoxCrs = 4326,
        Crs = 4326,
        Width = width,
        Height = 1,
        Format = RasterFormat.PNG
    };
}
