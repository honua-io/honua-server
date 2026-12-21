// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    private const int SourceSide = 64;

    // The three sources together hold 12288 samples, so a merged full-resolution scan is refused.
    private const int SampleBudgetBelowMosaic = 1000;

    [IntegrationTest]
    public Task GetMosaicImageTileAsync_SourcesExceedStatisticsBudget_RendersTileStretchedOverSourceRanges()
        => AssertMosaicTileStretchedOverSourceRangesAsync((store, rasterIds) => store.GetMosaicImageTileAsync(
            LayerId, rasterIds, RasterMergeStrategy.Newest, 0, 0, 0, RasterFormat.TIFF));

    [IntegrationTest]
    public Task GetMosaicImageTileAsync_GridWindowSourcesExceedStatisticsBudget_RendersTileStretchedOverSourceRanges()
        => AssertMosaicTileStretchedOverSourceRangesAsync((store, rasterIds) => store.GetMosaicImageTileAsync(
            LayerId, rasterIds, RasterMergeStrategy.Newest, WorldTileWindow, RasterFormat.TIFF));

    private static readonly RasterTileWindow WorldTileWindow = new()
    {
        MinX = -20037508.342789244,
        MinY = -20037508.342789244,
        MaxX = 20037508.342789244,
        MaxY = 20037508.342789244,
        Srid = 3857,
        TileWidth = 256,
        TileHeight = 256
    };

    private async Task AssertMosaicTileStretchedOverSourceRangesAsync(
        Func<PostgresRasterStore, long[], Task<RasterResult?>> requestTile)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var rasterIds = await SeedAdjacentSixteenBitRastersAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource), NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance, schemaName,
                new PostgresRasterStatisticsOptions { MaxDenseSampleSlots = SampleBudgetBelowMosaic });
            var readMergedStatistics = () => store.GetMosaicStatisticsAsync(LayerId, rasterIds, RasterMergeStrategy.Newest);
            await readMergedStatistics.Should().ThrowAsync<RasterStatisticsBudgetExceededException>();

            var image = await requestTile(store, rasterIds) ?? throw new InvalidOperationException("Expected a mosaic tile.");
            (await SampleGeoTiffAtWorldPointAsync(schemaName, image.Data, lon: -20, lat: 10)).Should().BeApproximately(127.5, 0.5);
            (await SampleGeoTiffAtWorldPointAsync(schemaName, image.Data, lon: 20, lat: 10)).Should().Be(255);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long[]> SeedAdjacentSixteenBitRastersAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ARRAY(
                SELECT insert_raster_data(@layerId, 'side-' || side.west, ST_AddBand(
                    ST_MakeEmptyRaster(@size, @size, side.west, 3200000, 100000, -100000, 0, 0, 3857),
                    '16BUI'::text, side.value, NULL))
                FROM (VALUES (-12800000.0::double precision, 1000.0::double precision), (-6400000.0, 2000.0), (0.0, 3000.0)) AS side(west, value));
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("size", SourceSide);
        return (long[])(await command.ExecuteScalarAsync())!;
    }
}
