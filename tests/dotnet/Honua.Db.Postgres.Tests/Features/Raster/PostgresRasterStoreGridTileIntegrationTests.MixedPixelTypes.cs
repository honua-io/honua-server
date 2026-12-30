// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    public enum MixedPixelTypeOrder
    {
        EightBitFirst,
        SixteenBitFirst,
    }

    [IntegrationTheory]
    [InlineData(RasterMergeStrategy.Average, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Average, MixedPixelTypeOrder.SixteenBitFirst)]
    [InlineData(RasterMergeStrategy.Max, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Max, MixedPixelTypeOrder.SixteenBitFirst)]
    [InlineData(RasterMergeStrategy.Min, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Min, MixedPixelTypeOrder.SixteenBitFirst)]
    public async Task GetMosaicImageTileAsync_Mixed8BitAnd16Bit_PreservesWidestPixelTypeRegardlessOfOrder(
        RasterMergeStrategy strategy,
        MixedPixelTypeOrder insertOrder)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var ids = await SeedMixed8And16BitPairAsync(schemaName, insertOrder);
            await AssertBothMosaicTileOverloadsPreserve16BitAsync(schemaName, ids, strategy);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task AssertBothMosaicTileOverloadsPreserve16BitAsync(
        string schemaName,
        long[] ids,
        RasterMergeStrategy strategy)
    {
        var window = new RasterTileWindow
        {
            MinX = 0,
            MaxX = 2,
            MinY = 0,
            MaxY = 1,
            Srid = 4326,
            TileWidth = 2,
            TileHeight = 1,
        };
        var store = CreateStore(schemaName);
        var windowTile = await store.GetMosaicImageTileAsync(LayerId, ids, strategy, window, RasterFormat.TIFF)
            ?? throw new InvalidOperationException("Expected mixed-type mosaic window tile.");
        var requestTile = await store.GetMosaicImageTileAsync(
            new RasterMosaicTileRequest
            {
                LayerId = LayerId,
                RasterIds = ids,
                MergeStrategy = strategy,
                Window = window,
                Format = RasterFormat.TIFF,
            })
            ?? throw new InvalidOperationException("Expected mixed-type mosaic request tile.");
        var expectedOverlap = strategy switch
        {
            RasterMergeStrategy.Average => 600.0,
            RasterMergeStrategy.Max => 1000.0,
            RasterMergeStrategy.Min => 200.0,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };

        await AssertMixedMosaicTileAsync(schemaName, windowTile.Data, expectedOverlap);
        await AssertMixedMosaicTileAsync(schemaName, requestTile.Data, expectedOverlap);
    }

    private async Task<long[]> SeedMixed8And16BitPairAsync(string schemaName, MixedPixelTypeOrder insertOrder)
    {
        var eightBitFirst = insertOrder == MixedPixelTypeOrder.EightBitFirst;
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH inputs AS (
                SELECT ST_AddBand(
                           ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326),
                           '8BUI'::text, 200, NULL) AS eight_bit,
                       ST_AddBand(
                           ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326),
                           '16BUI'::text, 1000, NULL) AS sixteen_bit
            )
            SELECT insert_raster_data(
                @layerId,
                CASE WHEN @eightBitFirst THEN 'eight' ELSE 'sixteen' END,
                CASE WHEN @eightBitFirst THEN eight_bit ELSE sixteen_bit END,
                NULL, '2024-01-01'::timestamptz, FALSE, '2024-01-01'::timestamptz) FROM inputs
            UNION ALL
            SELECT insert_raster_data(
                @layerId,
                CASE WHEN @eightBitFirst THEN 'sixteen' ELSE 'eight' END,
                CASE WHEN @eightBitFirst THEN sixteen_bit ELSE eight_bit END,
                NULL, '2024-01-02'::timestamptz, FALSE, '2024-01-02'::timestamptz) FROM inputs;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("eightBitFirst", eightBitFirst);

        var ids = new List<long>(2);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids.ToArray();
    }

    private async Task AssertMixedMosaicTileAsync(string schemaName, byte[] tileData, double expectedOverlap)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH actual AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_BandPixelType(rast, 1),
                   ST_Value(rast, 1, 1, 1),
                   ST_Value(rast, 1, 2, 1)
            FROM actual;
            """;
        command.Parameters.AddWithValue("data", tileData);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("16BUI", "mixed 8BUI/16BUI mosaic tiles must retain the widest pixel type");
        reader.GetDouble(1).Should().BeApproximately(expectedOverlap, 1e-6);
        reader.GetDouble(2).Should().BeApproximately(1000.0, 1e-6, "non-overlapping 16BUI pixels must not be clamped to 8BUI");
    }
}
