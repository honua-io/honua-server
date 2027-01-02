// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed class PostgresMigrationCatalogWriterFeatureCopyTests(PostgresFixture fixture)
{
    private readonly PostgresMigrationCatalogWriter _writer = new(NullLogger<PostgresMigrationCatalogWriter>.Instance);

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_GidKeyedSource_KeepsKeyAndIndexesWithItsOwnSequence()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyGidKey");
        try
        {
            await CreateGidKeyedParcelsAsync(schemaName);

            var outcome = await CopyAsync(schemaName, "parcels", "parcels_copy");

            outcome.Status.Should().Be(MigrationFeatureCopyStatus.Copied);
            (await PrimaryKeyColumnsAsync(schemaName, "parcels_copy")).Should().Be("gid");
            (await GistIndexCountAsync(schemaName, "parcels_copy")).Should().Be(1);
            (await ScalarAsync(schemaName, $"INSERT INTO {schemaName}.parcels_copy (parcel_name) VALUES ('east') RETURNING gid;"))
                .Should().Be(3);
            (await ScalarAsync(schemaName, $"INSERT INTO {schemaName}.parcels (parcel_name) VALUES ('west') RETURNING gid;"))
                .Should().Be(3, "the copy must not draw from the source table's sequence");
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_SourceWithOnlyNegativeKeys_StartsItsSequenceAtTheMinimum()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyNegativeKeys");
        try
        {
            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.wells (gid SERIAL PRIMARY KEY, well_name TEXT);
                INSERT INTO {schemaName}.wells (gid, well_name) VALUES (-2, 'deep'), (-1, 'shallow');
                """);

            var outcome = await CopyAsync(schemaName, "wells", "wells_copy");

            outcome.Status.Should().Be(MigrationFeatureCopyStatus.Copied);
            (await ScalarAsync(schemaName, $"INSERT INTO {schemaName}.wells_copy (well_name) VALUES ('new') RETURNING gid;"))
                .Should().Be(1);
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_TargetFilledFromAnotherSource_ReportsTargetHoldsOtherData()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyTargetOwner");
        try
        {
            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.us_roads (objectid SERIAL PRIMARY KEY, road_name TEXT);
                CREATE TABLE {schemaName}.eu_roads (objectid SERIAL PRIMARY KEY, road_name TEXT);
                INSERT INTO {schemaName}.us_roads (road_name) VALUES ('Route 66');
                INSERT INTO {schemaName}.eu_roads (road_name) VALUES ('E40');
                """);

            var first = await CopyAsync(schemaName, "us_roads", "roads");
            var sameSource = await CopyAsync(schemaName, "us_roads", "roads");
            var otherSource = await CopyAsync(schemaName, "eu_roads", "roads");

            first.Status.Should().Be(MigrationFeatureCopyStatus.Copied);
            sameSource.Status.Should().Be(MigrationFeatureCopyStatus.AlreadyApplied);
            otherSource.Status.Should().Be(MigrationFeatureCopyStatus.TargetHoldsOtherData);
            (await ScalarAsync(schemaName, $"SELECT string_agg(road_name, ',') FROM {schemaName}.roads;"))
                .Should().Be("Route 66");
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_TargetCreatedOutsideTheCopy_ReportsTargetHoldsOtherData()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyForeignTarget");
        try
        {
            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.us_roads (objectid SERIAL PRIMARY KEY, road_name TEXT);
                CREATE TABLE {schemaName}.roads (objectid SERIAL PRIMARY KEY, road_name TEXT);
                """);

            var outcome = await CopyAsync(schemaName, "us_roads", "roads");

            outcome.Status.Should().Be(MigrationFeatureCopyStatus.TargetHoldsOtherData);
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_CopyReplacedByStagingSwap_ReportsTargetHoldsOtherData()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopySwapped");
        try
        {
            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.us_roads (objectid SERIAL PRIMARY KEY, road_name TEXT);
                INSERT INTO {schemaName}.us_roads (road_name) VALUES ('Route 66');
                """);
            var first = await CopyAsync(schemaName, "us_roads", "roads");

            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.roads_staging (objectid SERIAL PRIMARY KEY, road_name TEXT);
                INSERT INTO {schemaName}.roads_staging (road_name) VALUES ('Imported elsewhere');
                DROP TABLE {schemaName}.roads RESTRICT;
                ALTER TABLE {schemaName}.roads_staging RENAME TO roads;
                """);
            var afterSwap = await CopyAsync(schemaName, "us_roads", "roads");

            first.Status.Should().Be(MigrationFeatureCopyStatus.Copied);
            afterSwap.Status.Should().Be(MigrationFeatureCopyStatus.TargetHoldsOtherData);
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DiscardFeatureCopyAsync_AfterTheSourceIsCorrected_LetsTheNextCopyReadItAgain()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyDiscard");
        try
        {
            await ExecuteAsync(schemaName, $"CREATE TABLE {schemaName}.us_roads (road_name TEXT); INSERT INTO {schemaName}.us_roads VALUES ('Route 66');");
            await CopyAsync(schemaName, "us_roads", "roads");
            await ExecuteAsync(schemaName, $"ALTER TABLE {schemaName}.us_roads ADD COLUMN gid SERIAL PRIMARY KEY;");

            await _writer.DiscardFeatureCopyAsync(fixture.ConnectionString, CopyRequest(schemaName, "us_roads", "roads"));
            var again = await CopyAsync(schemaName, "us_roads", "roads");

            again.Status.Should().Be(MigrationFeatureCopyStatus.Copied);
            (await PrimaryKeyColumnsAsync(schemaName, "roads")).Should().Be("gid");
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DiscardFeatureCopyAsync_TableNotCopiedFromTheSource_KeepsTheTable()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyDiscardOther");
        try
        {
            await ExecuteAsync(schemaName, $"CREATE TABLE {schemaName}.roads (road_name TEXT); INSERT INTO {schemaName}.roads VALUES ('Route 66');");

            await _writer.DiscardFeatureCopyAsync(fixture.ConnectionString, CopyRequest(schemaName, "us_roads", "roads"));

            (await ScalarAsync(schemaName, $"SELECT road_name FROM {schemaName}.roads;")).Should().Be("Route 66");
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DiscardFeatureCopyAsync_LayerCommitsWhileTheDiscardWaits_KeepsTheTableAndItsProvenance()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopyDiscardLive");
        try
        {
            await ExecuteAsync(schemaName, $"CREATE TABLE {schemaName}.us_roads (gid SERIAL PRIMARY KEY, road_name TEXT); INSERT INTO {schemaName}.us_roads (road_name) VALUES ('Route 66');");
            await CopyAsync(schemaName, "us_roads", "roads");
            await using var publisher = await fixture.DataSource.OpenConnectionAsync();
            await using var publish = await publisher.BeginTransactionAsync();
            await PublishUnderThePublishLockAsync(publish, schemaName, "roads");

            var discard = _writer.DiscardFeatureCopyAsync(fixture.ConnectionString, CopyRequest(schemaName, "us_roads", "roads"));
            await WaitUntilBlockedByAsync(publisher.ProcessID);
            await publish.CommitAsync();
            await discard;

            (await ScalarAsync(schemaName, $"SELECT road_name FROM {schemaName}.roads;")).Should().Be("Route 66");
            (await CopyAsync(schemaName, "us_roads", "roads")).Status.Should().Be(MigrationFeatureCopyStatus.AlreadyApplied);
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{schemaName}';");
            await DropAsync(schemaName);
        }
    }

    private static async Task PublishUnderThePublishLockAsync(NpgsqlTransaction transaction, string schemaName, string table)
    {
        await new LayerPublishLock(SchemaSearchPath.QualifyTable("layers"), schemaName, table)
            .AcquireAsync(transaction, CancellationToken.None);
        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column)
            SELECT COALESCE(max(layer_id), 0) + 100000, '{table}', '{schemaName}', '{table}', 'Geometry', 4326, 4326, 'gid' FROM honua.layers;
            """,
            transaction.Connection,
            transaction);
        await insert.ExecuteNonQueryAsync();
    }

    private async Task WaitUntilBlockedByAsync(int processId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var blocked = fixture.DataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @publisher = ANY (pg_blocking_pids(pid)))");
        blocked.Parameters.AddWithValue("publisher", processId);
        while (await blocked.ExecuteScalarAsync(timeout.Token) is not true)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    [IntegrationTest]
    public async Task CopyFeatureDataAsync_CopyOutlastingTheServingTimeouts_Completes()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("CopySlowSource");
        try
        {
            await ExecuteAsync(schemaName, $"""
                CREATE TABLE {schemaName}.wells (gid INT NOT NULL);
                INSERT INTO {schemaName}.wells VALUES (1);
                CREATE VIEW {schemaName}.slow_wells AS SELECT gid FROM {schemaName}.wells WHERE pg_sleep(2.5) IS NOT NULL;
                """);
            var serving = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Options = "-c statement_timeout=1000",
                CommandTimeout = 1
            };

            var outcome = await _writer.CopyFeatureDataAsync(
                serving.ConnectionString, CopyRequest(schemaName, "slow_wells", "wells_copy"));

            outcome.Should().BeEquivalentTo(new MigrationFeatureCopyOutcome { Status = MigrationFeatureCopyStatus.Copied, RowCount = 1 });
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    private Task CreateGidKeyedParcelsAsync(string schemaName)
        => ExecuteAsync(schemaName, $"""
            CREATE TABLE {schemaName}.parcels (
                gid SERIAL PRIMARY KEY,
                parcel_name TEXT NOT NULL,
                geom geometry(Point, 4326)
            );
            CREATE INDEX parcels_geom_idx ON {schemaName}.parcels USING GIST (geom);
            INSERT INTO {schemaName}.parcels (parcel_name, geom) VALUES
                ('north', ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326)),
                ('south', ST_SetSRID(ST_MakePoint(-157.9, 21.2), 4326));
            """);

    private Task<object?> PrimaryKeyColumnsAsync(string schemaName, string table)
        => ScalarAsync(schemaName, $"""
            SELECT string_agg(a.attname, ',')
            FROM pg_index i
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
            WHERE i.indrelid = '{schemaName}.{table}'::regclass AND i.indisprimary;
            """);

    private Task<object?> GistIndexCountAsync(string schemaName, string table)
        => ScalarAsync(schemaName, $"""
            SELECT COUNT(*)::int
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_am am ON am.oid = c.relam
            WHERE i.indrelid = '{schemaName}.{table}'::regclass AND am.amname = 'gist';
            """);

    private Task<MigrationFeatureCopyOutcome> CopyAsync(string schemaName, string sourceTable, string targetTable)
        => _writer.CopyFeatureDataAsync(fixture.ConnectionString, CopyRequest(schemaName, sourceTable, targetTable));

    private static MigrationFeatureCopyRequest CopyRequest(string schemaName, string sourceTable, string targetTable) => new()
    {
        SourceSchema = schemaName,
        SourceTable = sourceTable,
        TargetSchema = schemaName,
        TargetTable = targetTable
    };

    private async Task DropAsync(string schemaName)
    {
        await ExecuteAsync(schemaName, $"DELETE FROM honua.migration_feature_copies WHERE target_schema = '{schemaName}';");
        await fixture.DropSchemaAsync(schemaName);
    }

    private async Task ExecuteAsync(string schemaName, string sql)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string schemaName, string sql)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
