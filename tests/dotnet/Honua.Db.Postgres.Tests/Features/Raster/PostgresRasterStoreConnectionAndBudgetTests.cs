// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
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
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 2, 2);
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
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 4, 2);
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
    public async Task ReadClippedBandVectors_AdmittedAndExceededBudget_ExecutesClipCteAtMostOnce()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreConnectionAndBudgetTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertTwoBandRasterAsync(schemaName, "vec", 0);
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 2, 2);
            var provider = new SingleConnectionTrackingProvider(fixture.DataSource);
            var store = CreateStore(schemaName, provider);

            provider.ClearCommands();
            var admitted = await store.ReadClippedBandVectorsAsync(
                LayerId, [rasterId], RasterMergeStrategy.Newest, clip, 4326, bands: null, maxPixels: 100);
            admitted.ExceededPixelBudget.Should().BeFalse();
            admitted.Pixels.Should().HaveCount(4);
            provider.ExecutedCommands.Count(sql => sql.Contains("ST_Clip", StringComparison.OrdinalIgnoreCase))
                .Should().Be(1, "the clipped mosaic CTE must execute once, not separately for guard and read");

            provider.ClearCommands();
            var rejected = await store.ReadClippedBandVectorsAsync(
                LayerId, [rasterId], RasterMergeStrategy.Newest, clip, 4326, bands: null, maxPixels: 1);
            rejected.ExceededPixelBudget.Should().BeTrue();
            rejected.Pixels.Should().BeEmpty();
            rejected.BoundingPixelCount.Should().Be(4);
            provider.ExecutedCommands.Count(sql => sql.Contains("ST_Clip", StringComparison.OrdinalIgnoreCase))
                .Should().BeLessOrEqualTo(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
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

    private async Task<byte[]> MakeEnvelopeAsync(string schemaName, double xmin, double ymin, double xmax, double ymax)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_AsBinary(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 4326))";
        command.Parameters.AddWithValue("xmin", xmin);
        command.Parameters.AddWithValue("ymin", ymin);
        command.Parameters.AddWithValue("xmax", xmax);
        command.Parameters.AddWithValue("ymax", ymax);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private sealed class SingleConnectionTrackingProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        private int _openConnections;
        private int _maxConcurrent;
        private readonly ConcurrentQueue<string> _commands = new();

        public int MaxConcurrentConnections => Volatile.Read(ref _maxConcurrent);

        public IReadOnlyCollection<string> ExecutedCommands => _commands.ToArray();

        public void ClearCommands() => _commands.Clear();

        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var open = Interlocked.Increment(ref _openConnections);
            if (open > 1)
            {
                Interlocked.Decrement(ref _openConnections);
                throw new InvalidOperationException(
                    $"Attempted to open connection #{open} while another pooled connection is already held open.");
            }

            UpdateMax(open);
            var inner = await dataSource.OpenConnectionAsync(cancellationToken);
            return new TrackingDbConnection(inner, _commands, () => Interlocked.Decrement(ref _openConnections));
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation();
        }

        public async Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await operation();
        }

        private void UpdateMax(int value)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maxConcurrent);
                if (value <= current || Interlocked.CompareExchange(ref _maxConcurrent, value, current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class TrackingDbConnection(DbConnection inner, ConcurrentQueue<string> commands, Action onClose) : DbConnection
    {
        private int _closed;

        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => inner.BeginTransaction(isolationLevel);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken)
            => inner.BeginTransactionAsync(isolationLevel, cancellationToken);

        protected override DbCommand CreateDbCommand() => new TrackingDbCommand(inner.CreateCommand(), this, commands);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                MarkClosed();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            MarkClosed();
            await base.DisposeAsync();
            GC.SuppressFinalize(this);
        }

        private void MarkClosed()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                onClose();
            }
        }
    }

    private sealed class TrackingDbCommand(DbCommand inner, DbConnection connection, ConcurrentQueue<string> commands) : DbCommand
    {
        [AllowNull]
        public override string CommandText
        {
            get => inner.CommandText;
            set => inner.CommandText = value;
        }

        public override int CommandTimeout
        {
            get => inner.CommandTimeout;
            set => inner.CommandTimeout = value;
        }

        public override CommandType CommandType
        {
            get => inner.CommandType;
            set => inner.CommandType = value;
        }

        public override bool DesignTimeVisible
        {
            get => inner.DesignTimeVisible;
            set => inner.DesignTimeVisible = value;
        }

        public override UpdateRowSource UpdatedRowSource
        {
            get => inner.UpdatedRowSource;
            set => inner.UpdatedRowSource = value;
        }

        protected override DbConnection? DbConnection
        {
            get => connection;
            set => inner.Connection = value;
        }

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = value;
        }

        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        public override int ExecuteNonQuery()
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteNonQuery();
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        public override object? ExecuteScalar()
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteScalar();
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteScalarAsync(cancellationToken);
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            commands.Enqueue(inner.CommandText);
            return inner.ExecuteReaderAsync(behavior, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }
}
