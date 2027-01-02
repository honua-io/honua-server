// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterMapRendererTests
{
    private const string AnalyticGrayValues = "ARRAY[ARRAY[100, 1000], ARRAY[2000, 3000]]";

    private static readonly (int Band, int X, int Y)[] _everyAlphaPixel = [(2, 1, 1), (2, 2, 1), (2, 1, 2), (2, 2, 2)];

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_StretchedGrayWithRecordedAlpha_KeepsTheAbsoluteOpacity()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("gray-alpha", TwoBandRasterSql("16BUI", AnalyticGrayValues, "ARRAY[ARRAY[65535, 13107], ARRAY[32896, 65535]]")),
                [(1, 100, 3000), (2, 13107, 65535)]);
            await fixture.ExecuteAsync("UPDATE raster_data SET second_band_is_alpha = TRUE;", schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (_, numBands, alpha) = await InspectEncodedRasterAsync(schemaName, map.Data, _everyAlphaPixel);
            numBands.Should().Be(2);
            alpha.Should().Equal(255d, 51d, 128d, 255d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_StretchedTwoDataBands_DrawsBandOneOpaque()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("two-data-bands", TwoBandRasterSql("16BUI", AnalyticGrayValues, "ARRAY[ARRAY[300, 500], ARRAY[700, 900]]")),
                [(1, 100, 3000), (2, 300, 900)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (_, numBands, values) = await InspectEncodedRasterAsync(
                schemaName, map.Data, [.. _everyAlphaPixel, (1, 1, 1), (1, 2, 2)]);
            numBands.Should().Be(2);
            values.Should().Equal(255d, 255d, 255d, 255d, 0d, 255d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_ByteRangeTwoDataBands_DrawsOnlyBandOne()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("two-byte-bands", TwoBandRasterSql("8BUI", "ARRAY[ARRAY[10, 20], ARRAY[30, 40]]", "ARRAY[ARRAY[0, 128], ARRAY[255, 255]]")),
                [(1, 10, 40), (2, 0, 255)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (_, numBands, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (1, 2, 2)]);
            numBands.Should().Be(1, "band two is data, not opacity");
            values.Should().Equal(10d, 40d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_FloatZeroToOne_StretchesToFullGreyscale()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedRasterWithStatisticsAsync(
                schemaName,
                ("float-unit-range",
                """
                ST_SetValues(
                    ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '32BF'::text, 0, NULL),
                    1, 1, 1, ARRAY[ARRAY[0.0, 0.3], ARRAY[0.6, 0.9]]::double precision[][])
                """),
                [(1, 0, 0.9)]);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, TwoByTwoPngRequest());

            var (_, _, values) = await InspectEncodedRasterAsync(schemaName, map.Data, [(1, 1, 1), (1, 2, 2)]);
            values[0].Should().Be(0d);
            values[1].Should().BeApproximately(255d, 1d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static string TwoBandRasterSql(string pixelType, string firstValues, string secondValues)
        => $"""
            ST_SetValues(
                ST_AddBand(
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{pixelType}'::text, 0, NULL),
                        1, 1, 1, {firstValues}::double precision[][]),
                    '{pixelType}'::text, 0, NULL),
                2, 1, 1, {secondValues}::double precision[][])
            """;
}
