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
