// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Tests.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class LayerExtentSqlTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task LayerExtent_StatePlaneParcelsToWgs84_ContainsEveryTransformedGeometryWithoutTransformingRows()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("""
            CREATE TEMP TABLE extent_parcels (id integer, geom geometry) ON COMMIT DROP;
            INSERT INTO extent_parcels
            SELECT g, ST_Buffer(ST_SetSRID(ST_Point(6000000 + (g % 40) * 2500.0, 1900000 + (g / 40) * 2500.0), 2227), 300)
            FROM generate_series(0, 1599) AS g;
            INSERT INTO extent_parcels VALUES (0, NULL), (-1, ST_SetSRID('POLYGON EMPTY'::geometry, 2227));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var sql = PostgreSqlLayerPublishingService.BuildLayerExtentSql(
            new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_parcels", "geom"));
        var catalog = await ReadExtentAsync(transaction, sql, targetSrid: 4326);
        var exact = await ReadExtentAsync(
            transaction,
            "SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) FROM (SELECT ST_Extent(ST_Transform(geom, 4326)) AS e FROM extent_parcels) s",
            targetSrid: 4326);
        var stored = await ReadExtentAsync(transaction, sql, targetSrid: 2227);

        catalog.MinX.Should().BeLessThanOrEqualTo(exact.MinX).And.BeApproximately(exact.MinX, 0.002);
        catalog.MinY.Should().BeLessThanOrEqualTo(exact.MinY).And.BeApproximately(exact.MinY, 0.002);
        catalog.MaxX.Should().BeGreaterThanOrEqualTo(exact.MaxX).And.BeApproximately(exact.MaxX, 0.002);
        catalog.MaxY.Should().BeGreaterThanOrEqualTo(exact.MaxY).And.BeApproximately(exact.MaxY, 0.002);
        stored.MinX.Should().BeApproximately(5_999_700, 1);
        stored.MinY.Should().BeApproximately(1_899_700, 1);
        stored.MaxX.Should().BeApproximately(6_097_800, 1);
        stored.MaxY.Should().BeApproximately(1_997_800, 1);
    }

    [IntegrationTest]
    public async Task LayerExtent_SinglePoint_IsThatPointInTheTargetSrid()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand(
            "CREATE TEMP TABLE extent_point (geom geometry) ON COMMIT DROP; INSERT INTO extent_point VALUES (ST_SetSRID(ST_Point(0, 0), 3857));",
            connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_point", "geom")),
            targetSrid: 4326);

        new[] { extent.MinX, extent.MinY, extent.MaxX, extent.MaxY }.Should().OnlyContain(value => Math.Abs(value) < 1e-9);
    }

    [IntegrationTheory]
    [InlineData(3413, 1)]
    [InlineData(3031, -1)]
    public async Task LayerExtent_PolarBoxAroundThePole_ReachesThePoleAcrossEveryLongitude(int polarSrid, int pole)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand($"""
            CREATE TEMP TABLE extent_polar (geom geometry) ON COMMIT DROP;
            INSERT INTO extent_polar VALUES
                (ST_SetSRID(ST_Point(-1000, -1000), {polarSrid})),
                (ST_SetSRID(ST_Point(1000, 1000), {polarSrid})),
                (ST_SetSRID(ST_Point(0, 0), {polarSrid}));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_polar", "geom")),
            targetSrid: 4326);

        (extent.MinX, extent.MaxX).Should().Be((-180d, 180d));
        (pole > 0 ? extent.MaxY : extent.MinY).Should().Be(90d * pole);
    }

    [IntegrationTest]
    public async Task LayerExtent_ExtremumBetweenOutlineSamples_StillContainsTheFeature()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("""
            CREATE TEMP TABLE extent_arc (geom geometry) ON COMMIT DROP;
            INSERT INTO extent_arc VALUES
                (ST_SetSRID(ST_Point(-1000000, 1000000), 3413)),
                (ST_SetSRID(ST_Point(2000000, 2000000), 3413)),
                (ST_SetSRID(ST_Point(0, 1000000), 3413));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_arc", "geom")),
            targetSrid: 4326);
        var exact = await ReadExtentAsync(
            transaction,
            "SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) FROM (SELECT ST_Extent(ST_Transform(geom, 4326)) AS e FROM extent_arc) s",
            targetSrid: 4326);

        extent.MaxY.Should().BeGreaterThanOrEqualTo(exact.MaxY).And.BeApproximately(exact.MaxY, 0.001);
    }

    [UnitTest]
    public void CreateLayerTimeSpanCommand_UsesExtentTimeoutBudgetInsteadOfDefault30Seconds()
    {
        var layer = new PostgreSqlLayerPublishingService.LayerExtentRefreshMetadata(
            LayerId: 42,
            LayerName: "events",
            Schema: "public",
            Table: "events",
            GeometryColumn: "geom",
            SourceSrid: 4326,
            IsManagedStore: false,
            PublishedSrid: 4326);
        var columns = new PostgreSqlLayerPublishingService.LayerTimeColumns(
            new PostgreSqlLayerPublishingService.TimeColumn("recorded_at", "recorded_at"),
            new PostgreSqlLayerPublishingService.TimeColumn("ended_at", "ended_at"));

        using var command = PostgreSqlLayerPublishingService.CreateLayerTimeSpanCommand(
            transaction: null,
            new PostgreSqlLayerPublishingService.LayerTimeScan(layer, columns));

        command.CommandTimeout.Should().Be(300);
        command.CommandText.Should().Contain("MIN(\"recorded_at\")");
        command.CommandText.Should().Contain("MAX(\"ended_at\")");
    }

    [IntegrationTest]
    public async Task RefreshEditedLayerExtentsAsync_WhenLayerSourceIsMissing_LogsServiceAndLayerAndAdvancesCursor()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ExtentSyncLog");
        var environment = $"extent_log_{Guid.NewGuid():N}";
        var serviceName = $"extent_svc_{Guid.NewGuid():N}";
        int? publishedLayerId = null;
        try
        {
            await EnsureEditedExtentTablesAsync();
            await fixture.ExecuteAsync($"""
                CREATE TABLE "{schema}".broken_source (
                    id integer PRIMARY KEY,
                    geom geometry(Point, 4326)
                );
                INSERT INTO "{schema}".broken_source VALUES (1, ST_SetSRID(ST_MakePoint(1, 2), 4326));
                """);

            var logger = new CapturingLogger<PostgreSqlLayerPublishingService>();
            var schemaConfig = new PostgresSchemaConfiguration("honua", schema, [schema, "public"]);
            var graphStore = new PostgresMetadataV2GraphStore(
                new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
                environment,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName: "honua");
            var publisher = new PostgreSqlLayerPublishingService(
                new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance, null, schemaConfig),
                graphStore,
                logger,
                metadataSchema: "honua",
                featureStoreConnections: new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
                schemaConfiguration: schemaConfig);

            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { SearchPath = "honua,public" }.ConnectionString;
            var published = await publisher.PublishLayerAsync(connectionString, new LayerPublishRequest
            {
                Schema = schema,
                Table = "broken_source",
                LayerName = "Broken Source",
                ServiceName = serviceName,
                PrimaryKey = "id",
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                Enabled = true
            });
            publishedLayerId = published.StorageLayerId;

            await fixture.ExecuteAsync($"DROP TABLE \"{schema}\".broken_source;");
            var generation = await InsertFeatureChangeAsync(published.StorageLayerId);

            await publisher.RefreshEditedLayerExtentsAsync(connectionString, environment);

            logger.Entries.Should().Contain(entry =>
                entry.Level >= LogLevel.Warning
                && entry.Exception is not null
                && entry.Message.Contains(serviceName, StringComparison.Ordinal)
                && entry.Message.Contains(published.StorageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
            (await ReadCursorGenerationAsync(environment)).Should().BeGreaterThanOrEqualTo(generation);
        }
        finally
        {
            await CleanupEditedExtentTestAsync(schema, environment, serviceName, publishedLayerId);
        }
    }

    private async Task EnsureEditedExtentTablesAsync()
    {
        var baseSeed = await File.ReadAllTextAsync(RepositoryPaths.Resolve("tests", "seed", "base-schema.sql"));
        var replication = await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "012_AddReplicationDurability.sql"));
        var prefix = await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "241_ActivateFeatureChangePrefix.sql"));
        var cursor = (await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "247_CreateLayerExtentRefreshCursor.sql")))
            .Replace("$HonuaSchema$", "honua", StringComparison.Ordinal);
        await fixture.ApplyGlobalSeedSqlAsync($"SET search_path TO honua, public;\n{baseSeed}\n{replication}\n{prefix}\n{cursor}");
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, "honua");
    }

    private async Task<long> InsertFeatureChangeAsync(int layerId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            VALUES (nextval('honua.sync_generation'), @layerId, 1, 1)
            RETURNING generation;
            """, connection);
        command.Parameters.AddWithValue("layerId", layerId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<long?> ReadCursorGenerationAsync(string environment)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT generation FROM honua.layer_extent_refresh_cursor WHERE environment = @environment", connection);
        command.Parameters.AddWithValue("environment", environment);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task CleanupEditedExtentTestAsync(string schema, string environment, string serviceName, int? layerId)
    {
        await fixture.ApplyGlobalSeedSqlAsync("""
            DELETE FROM honua.layer_extent_refresh_cursor WHERE environment = @environment;
            DELETE FROM honua.feature_changes WHERE layer_id = @layerId;
            DELETE FROM honua.layer_fields WHERE layer_id = @layerId;
            DELETE FROM honua.service_layers WHERE service_name = @serviceName;
            DELETE FROM honua.layers WHERE layer_id = @layerId;
            DELETE FROM honua.services WHERE service_name = @serviceName;
            DELETE FROM honua.metadata_v2_current WHERE environment = @environment;
            DELETE FROM honua.metadata_v2_snapshots WHERE environment = @environment;
            """, command =>
        {
            command.Parameters.AddWithValue("environment", environment);
            command.Parameters.AddWithValue("serviceName", serviceName);
            command.Parameters.AddWithValue("layerId", layerId ?? -1);
        });
        await fixture.DropSchemaAsync(schema);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private static async Task<(double MinX, double MinY, double MaxX, double MaxY)> ReadExtentAsync(
        NpgsqlTransaction transaction, string sql, int targetSrid)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("sourceSrid", 2227);
        command.Parameters.AddWithValue("targetSrid", targetSrid);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3));
    }
}
