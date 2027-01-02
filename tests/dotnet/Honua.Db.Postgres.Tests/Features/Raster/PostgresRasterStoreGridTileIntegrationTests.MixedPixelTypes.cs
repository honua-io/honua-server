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
            var ids = await SeedMixed8And16BitPairAsync(
                schemaName, new MixedPixelSeed(insertOrder, EightBitValue: 200, SixteenBitValue: 1000));
            await AssertStretchedMixedMosaicDoesNotClamp16BitAsync(schemaName, ids, strategy);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(RasterMergeStrategy.Average, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Max, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Min, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Newest, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Oldest, MixedPixelTypeOrder.EightBitFirst)]
    [InlineData(RasterMergeStrategy.Newest, MixedPixelTypeOrder.SixteenBitFirst)]
    [InlineData(RasterMergeStrategy.Oldest, MixedPixelTypeOrder.SixteenBitFirst)]
    public async Task GetMosaicImageTileAsync_InRangeMixed8BitAnd16Bit_Retains16BitBandPixelType(
        RasterMergeStrategy strategy,
        MixedPixelTypeOrder insertOrder)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var ids = await SeedMixed8And16BitPairAsync(
                schemaName, new MixedPixelSeed(insertOrder, EightBitValue: 10, SixteenBitValue: 200));
            var (windowTile, requestTile) = await FetchBothMosaicTileOverloadsAsync(schemaName, ids, strategy);
            var expectedOverlap = strategy switch
            {
                RasterMergeStrategy.Average => 105.0,
                RasterMergeStrategy.Max => 200.0,
                RasterMergeStrategy.Min => 10.0,
                RasterMergeStrategy.Newest => insertOrder == MixedPixelTypeOrder.EightBitFirst ? 200.0 : 10.0,
                RasterMergeStrategy.Oldest => insertOrder == MixedPixelTypeOrder.EightBitFirst ? 10.0 : 200.0,
                _ => throw new ArgumentOutOfRangeException(nameof(strategy))
            };

            await AssertUnstretchedMixedMosaicTileAsync(schemaName, windowTile.Data, expectedOverlap);
            await AssertUnstretchedMixedMosaicTileAsync(schemaName, requestTile.Data, expectedOverlap);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(RasterMergeStrategy.Average)]
    [InlineData(RasterMergeStrategy.Max)]
    [InlineData(RasterMergeStrategy.Min)]
    [InlineData(RasterMergeStrategy.Newest)]
    [InlineData(RasterMergeStrategy.Oldest)]
    public async Task GetMosaicImageTileAsync_OnlyOneRasterDeclaresNoData_KeepsItsNoDataPixelsMasked(RasterMergeStrategy strategy)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var ids = await SeedUndeclaredThenDeclaredNoDataPairAsync(schemaName);
            var (windowTile, requestTile) = await FetchBothMosaicTileOverloadsAsync(schemaName, ids, strategy);

            (await ReadFirstRowAsync(schemaName, windowTile.Data)).Should().Equal(10d, null);
            (await ReadFirstRowAsync(schemaName, requestTile.Data)).Should().Equal(10d, null);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long[]> SeedUndeclaredThenDeclaredNoDataPairAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId, 'undeclared',
                ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '8BUI'::text, 10, NULL),
                NULL, '2024-01-01'::timestamptz, FALSE, '2024-01-01'::timestamptz)
            UNION ALL
            SELECT insert_raster_data(
                @layerId, 'declared',
                ST_AddBand(ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326), '8BUI'::text, 255, 255),
                NULL, '2024-01-02'::timestamptz, FALSE, '2024-01-02'::timestamptz);
            """;
        command.Parameters.AddWithValue("layerId", LayerId);

        var ids = new List<long>(2);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids.ToArray();
    }

    private async Task<double?[]> ReadFirstRowAsync(string schemaName, byte[] tileData)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH actual AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_Value(rast, 1, 1, 1), ST_Value(rast, 1, 2, 1) FROM actual;
            """;
        command.Parameters.AddWithValue("data", tileData);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return [reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.IsDBNull(1) ? null : reader.GetDouble(1)];
    }

    private async Task AssertStretchedMixedMosaicDoesNotClamp16BitAsync(
        string schemaName,
        long[] ids,
        RasterMergeStrategy strategy)
    {
        var (windowTile, requestTile) = await FetchBothMosaicTileOverloadsAsync(schemaName, ids, strategy);
        var overlapRange = strategy switch
        {
            RasterMergeStrategy.Average => new ValueRange(127.0, 128.0),
            RasterMergeStrategy.Max => new ValueRange(255.0, 255.0),
            RasterMergeStrategy.Min => new ValueRange(0.0, 0.0),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };

        await AssertStretchedMixedMosaicTileAsync(schemaName, windowTile.Data, overlapRange);
        await AssertStretchedMixedMosaicTileAsync(schemaName, requestTile.Data, overlapRange);
    }

    private async Task<(RasterResult WindowTile, RasterResult RequestTile)> FetchBothMosaicTileOverloadsAsync(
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
        return (windowTile, requestTile);
    }

    private readonly record struct MixedPixelSeed(MixedPixelTypeOrder InsertOrder, int EightBitValue, int SixteenBitValue);

    private readonly record struct ValueRange(double Min, double Max);

    private async Task<long[]> SeedMixed8And16BitPairAsync(string schemaName, MixedPixelSeed seed)
    {
        var eightBitFirst = seed.InsertOrder == MixedPixelTypeOrder.EightBitFirst;
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH inputs AS (
                SELECT ST_AddBand(
                           ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326),
                           '8BUI'::text, @eightBitValue, NULL) AS eight_bit,
                       ST_AddBand(
                           ST_MakeEmptyRaster(2, 1, 0, 1, 1, -1, 0, 0, 4326),
                           '16BUI'::text, @sixteenBitValue, NULL) AS sixteen_bit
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
        command.Parameters.AddWithValue("eightBitValue", seed.EightBitValue);
        command.Parameters.AddWithValue("sixteenBitValue", seed.SixteenBitValue);

        var ids = new List<long>(2);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids.ToArray();
    }

    private async Task AssertStretchedMixedMosaicTileAsync(
        string schemaName,
        byte[] tileData,
        ValueRange overlapRange)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH actual AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_Value(rast, 1, 1, 1, false),
                   ST_Value(rast, 1, 2, 1, false)
            FROM actual;
            """;
        command.Parameters.AddWithValue("data", tileData);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetDouble(0).Should().BeInRange(
            overlapRange.Min,
            overlapRange.Max,
            "merged 16BUI values must not be clamped to 8BUI before display stretch");
        reader.GetDouble(1).Should().BeApproximately(
            255.0,
            1e-6,
            "non-overlapping 16BUI pixels must stretch to 255 rather than clamping to 255/1000");
    }

    private async Task AssertUnstretchedMixedMosaicTileAsync(string schemaName, byte[] tileData, double expectedOverlap)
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
        reader.GetDouble(2).Should().BeApproximately(200.0, 1e-6);
    }
}
