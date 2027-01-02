// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterStoreConnectionAndBudgetTests(PostgresFixture fixture)
{
    private const int LayerId = 2901;

    [IntegrationTest]
    public async Task SingleConnection_ClippedStatisticsAndHistogramsWithStretch_ReuseOpenConnection()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertTwoBandRasterAsync(schemaName, "r1", 0);
            var clip = await MakeEnvelopeAsync(schemaName, (0, 0, 2, 2));
            var provider = new SingleConnectionTrackingProvider(fixture.DataSource);
            var store = CreateStore(schemaName, provider);

            var percentClip = new RasterIdentifyRendering(
                Stretch: new RasterStretch { StretchType = RasterStretchType.PercentClip, MinPercent = 1, MaxPercent = 99 },
                Colormap: null,
                Clip: null);

            var stats = await store.GetClippedStatisticsAsync(LayerId, rasterId, clip, 4326, bands: null, rendering: percentClip);
            stats.Should().HaveCount(2);

            var histograms = await store.GetClippedHistogramsAsync(LayerId, rasterId, clip, 4326, bands: null, binCount: 16, rendering: percentClip);
            histograms.Should().HaveCount(2);

            var renderedStats = await store.GetStatisticsAsync(LayerId, rasterId, bands: null, rendering: percentClip);
            renderedStats.Should().HaveCount(2);

            var tile = await store.GetImageTileAsync(
                LayerId,
                rasterId,
                new RasterTileWindow { MinX = 0, MinY = 0, MaxX = 2, MaxY = 2, Srid = 4326, TileWidth = 4, TileHeight = 4 });
            tile.Should().NotBeNull();

            provider.MaxConcurrentConnections.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task SingleConnection_ClippedMosaicStatisticsAndHistogramsWithStretch_ReuseOpenConnection()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId1 = await InsertTwoBandRasterAsync(schemaName, "m1", 0);
            var rasterId2 = await InsertTwoBandRasterAsync(schemaName, "m2", 2);
            var clip = await MakeEnvelopeAsync(schemaName, (0, 0, 4, 2));
            var provider = new SingleConnectionTrackingProvider(fixture.DataSource);
            var store = CreateStore(schemaName, provider);

            var percentClip = new RasterIdentifyRendering(
                Stretch: new RasterStretch { StretchType = RasterStretchType.PercentClip, MinPercent = 1, MaxPercent = 99 },
                Colormap: null,
                Clip: null);

            var stats = await store.GetClippedMosaicStatisticsAsync(
                LayerId, [rasterId1, rasterId2], RasterMergeStrategy.Newest, clip, 4326, bands: null, rendering: percentClip);
            stats.Should().HaveCount(2);

            var histograms = await store.GetClippedMosaicHistogramsAsync(
                LayerId, [rasterId1, rasterId2], RasterMergeStrategy.Newest, clip, 4326, bands: null, binCount: 16, rendering: percentClip);
            histograms.Should().HaveCount(2);

            provider.MaxConcurrentConnections.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ReadClippedBandVectors_AdmittedAndExceededBudget_ClipsOnceAndNeverForOversizedAoi()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertTwoBandRasterAsync(schemaName, "vec", 0);
            var clip = await MakeEnvelopeAsync(schemaName, (0, 0, 2, 2));
            var provider = new SingleConnectionTrackingProvider(fixture.DataSource);
            var store = CreateStore(schemaName, provider);

            provider.ClearCommands();
            var admitted = await store.ReadClippedBandVectorsAsync(
                LayerId, [rasterId], RasterMergeStrategy.Newest, clip, 4326, bands: null, maxPixels: 100);
            admitted.ExceededPixelBudget.Should().BeFalse();
            admitted.Pixels.Should().HaveCount(4);
            provider.ExecutedCommands.Count(sql => sql.Contains("ST_Clip(", StringComparison.OrdinalIgnoreCase))
                .Should().Be(1, "the clipped mosaic CTE must execute once, not separately for guard and read");

            provider.ClearCommands();
            var rejected = await store.ReadClippedBandVectorsAsync(
                LayerId, [rasterId], RasterMergeStrategy.Newest, clip, 4326, bands: null, maxPixels: 1);
            rejected.ExceededPixelBudget.Should().BeTrue();
            rejected.Pixels.Should().BeEmpty();
            rejected.Bands.Should().Equal(1, 2);
            rejected.BoundingPixelCount.Should().Be(4);
            provider.ExecutedCommands.Count(sql => sql.Contains("ST_Clip(", StringComparison.OrdinalIgnoreCase))
                .Should().Be(0, "an oversized AOI must be refused before its blocks are clipped and merged");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ReadClippedBandVectors_AoiPastThePixels_CountsOnlyCoveredPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertTwoBandRasterAsync(schemaName, "covered", 0);
            var bandlessId = await InsertBandlessRasterAsync(schemaName);
            var clip = await MakeEnvelopeAsync(schemaName, (-50, -50, 50, 50));
            var store = CreateStore(schemaName, new SingleConnectionTrackingProvider(fixture.DataSource));

            var vectors = await store.ReadClippedBandVectorsAsync(
                LayerId, [rasterId, bandlessId], RasterMergeStrategy.Newest, clip, 4326, bands: null, maxPixels: 4);

            vectors.ExceededPixelBudget.Should().BeFalse();
            vectors.Pixels.Should().HaveCount(4);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task BackfillStatistics_WhenLockHeldLongerThanDefaultLockTimeout_WaitsUnderComputeBudget()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertTwoBandRasterAsync(schemaName, "lock-wait", 0);
            var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
            settings.Options = $"{settings.Options} -c lock_timeout=500 -c statement_timeout=500".Trim();
            settings.CommandTimeout = 2;
            await using var boundedDataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            var store = CreateStore(schemaName, new SingleConnectionTrackingProvider(boundedDataSource));

            var rasterLockKey = unchecked((int)rasterId ^ (int)(rasterId >>> 32));
            var singleStats = await RunWhileAdvisoryLockHeldAsync(
                schemaName, (0x0484_5222, rasterLockKey), () => store.GetStatisticsAsync(LayerId, rasterId));
            singleStats.Should().HaveCount(2);

            var mosaicStats = await RunWhileAdvisoryLockHeldAsync(
                schemaName, (0x0484_5223, LayerId),
                () => store.GetMosaicStatisticsAsync(LayerId, [rasterId], RasterMergeStrategy.Newest));
            mosaicStats.Should().HaveCount(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<RasterStatistics[]> RunWhileAdvisoryLockHeldAsync(
        string schemaName,
        (int Namespace, int Key) advisoryLock,
        Func<Task<RasterStatistics[]>> operation)
    {
        await using var holderConnection = await fixture.GetConnectionAsync(schemaName);
        await using var holderTransaction = await holderConnection.BeginTransactionAsync();
        await using (var lockCommand = holderConnection.CreateCommand())
        {
            lockCommand.Transaction = holderTransaction;
            lockCommand.CommandText = "SELECT pg_advisory_xact_lock(@ns, @key)";
            lockCommand.Parameters.AddWithValue("ns", advisoryLock.Namespace);
            lockCommand.Parameters.AddWithValue("key", advisoryLock.Key);
            await lockCommand.ExecuteNonQueryAsync();
        }

        var waiterTask = operation();
        await Task.Delay(TimeSpan.FromMilliseconds(2300));
        waiterTask.IsCompleted.Should().BeFalse("waiter must stay blocked under compute budget until the lock holder finishes");

        await holderTransaction.CommitAsync();
        return await waiterTask;
    }

    private static PostgresRasterStore CreateStore(string schemaName, IAdoNetDatabaseConnectionProvider provider)
        => new(
            provider,
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task CreateRasterTablesAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {RasterBlockStorage.RasterDataTableDdl}

            CREATE TABLE IF NOT EXISTS raster_statistics (
                id BIGSERIAL PRIMARY KEY,
                raster_data_id BIGINT NOT NULL REFERENCES raster_data(id) ON DELETE CASCADE,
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

            CREATE TABLE IF NOT EXISTS raster_layer_statistics (
                layer_id INTEGER NOT NULL,
                merge_strategy VARCHAR(32) NOT NULL,
                raster_signature TEXT NOT NULL,
                band_number INTEGER NOT NULL,
                min_value DOUBLE PRECISION,
                max_value DOUBLE PRECISION,
                mean_value DOUBLE PRECISION,
                std_dev DOUBLE PRECISION,
                valid_pixel_count BIGINT,
                nodata_pixel_count BIGINT,
                computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (layer_id, merge_strategy, raster_signature, band_number)
            );
            """;
        await command.ExecuteNonQueryAsync();
        await fixture.InstallRasterBlocksAsync(schemaName);
    }

    private async Task<long> InsertTwoBandRasterAsync(string schemaName, string name, double upperLeftX)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_SetValues(
                    ST_SetValues(
                        ST_AddBand(
                            ST_AddBand(
                                ST_MakeEmptyRaster(2, 2, @upperLeftX, 2, 1, -1, 0, 0, 4326),
                                '32BF'::text, 0, NULL),
                            '32BF'::text, 0, NULL),
                        1, 1, 1,
                        ARRAY[ARRAY[1::double precision, 2::double precision],
                              ARRAY[3::double precision, 4::double precision]]),
                    2, 1, 1,
                    ARRAY[ARRAY[2::double precision, 4::double precision],
                          ARRAY[6::double precision, 8::double precision]]),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> InsertBandlessRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId, 'bandless', ST_MakeEmptyRaster(100, 100, 0, 2, 1, -1, 0, 0, 4326),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<byte[]> MakeEnvelopeAsync(
        string schemaName,
        (double XMin, double YMin, double XMax, double YMax) bounds)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_AsBinary(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 4326))";
        command.Parameters.AddWithValue("xmin", bounds.XMin);
        command.Parameters.AddWithValue("ymin", bounds.YMin);
        command.Parameters.AddWithValue("xmax", bounds.XMax);
        command.Parameters.AddWithValue("ymax", bounds.YMax);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }
}
