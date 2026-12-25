// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// The reader's pool holds one connection, so every read in a test shares one database session.
// A transaction that completes anywhere in the cluster changes the snapshot, so a test that needs
// two reads under one snapshot repeats them.
public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private const int ManyRows = 10_000;
    private const long ManyPoints = 252 + ManyRows;

    // No table in these tests holds this many rows, so a read that returns it did not scan.
    private const long PlantedTotal = 777_777;

    private const int Attempts = 50;

    [IntegrationTest]
    public async Task CountAsync_WholeLargeTable_ReturnsTheTotalItsSessionRemembers()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);

        var remembered = await ReadUntilRememberedAsync("points", () => reader.CountAsync(1, new FeatureQuery()));

        remembered.Should().EndWith($" {ManyPoints}");
        (await ReadsPlantedTotalAsync("points", () => reader.CountAsync(1, new FeatureQuery()))).Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData(null, 1)]
    [InlineData(100, 0)]
    [InlineData(10_000, 0)]
    public async Task QueryAsync_PageOfALargeTable_RemembersTheTotalItReadWithThePage(int? offset, int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Limit = 100, Offset = offset, ExcludeAttributes = true };
        var first = await reader.QueryAsync(1, query);

        var remembered = await ReadUntilRememberedAsync("points", async () => (await reader.QueryAsync(1, query)).TotalCount);
        var again = await reader.QueryAsync(1, query);

        remembered.Should().EndWith($" {ManyPoints}");
        first.TotalCount.Should().Be(ManyPoints);
        again.TotalCount.Should().Be(ManyPoints);
        again.Items.Select(row => row.Id).Should().Equal(first.Items.Select(row => row.Id));
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("__honua_total_basis", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(100)]
    [InlineData(10_000)]
    public async Task QueryAsync_LaterPageOfALargeTable_ReturnsTheRememberedTotalWithoutScanning(int offset)
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Limit = 100, Offset = offset, ExcludeAttributes = true };

        var reused = await ReadsPlantedTotalAsync("points", async () => (await reader.QueryAsync(1, query)).TotalCount);

        reused.Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("insert")]
    [InlineData("delete")]
    [InlineData("truncate")]
    public async Task CountAsync_AfterAnotherSessionCommits_ScansTheTableAgain(string change)
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);
        (await ReadUntilRememberedAsync("points", () => reader.CountAsync(1, new FeatureQuery()))).Should().NotBeNull();
        await PlantRememberedTotalAsync("points");

        await fixture.ExecuteAsync(change switch
        {
            "insert" => $"INSERT INTO {_schema}.points (id, name) VALUES (5000000, 'late');",
            "delete" => $"DELETE FROM {_schema}.points WHERE id = 1;",
            _ => $"TRUNCATE {_schema}.points;"
        });

        var expected = change switch { "insert" => ManyPoints + 1, "delete" => ManyPoints - 1, _ => 0 };
        (await reader.CountAsync(1, new FeatureQuery())).Should().Be(expected);
        (await reader.QueryAsync(1, new FeatureQuery { Limit = 10, Offset = 10 })).TotalCount.Should().Be(expected);
    }

    [IntegrationTest]
    public async Task CountAsync_RowsOfAnOpenTransaction_AreCountedOnceItCommits()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);
        await using var writer = new NpgsqlConnection(fixture.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {_schema}.points (id, name) VALUES (5000000, 'pending');", writer, transaction))
        {
            await insert.ExecuteNonQueryAsync();
        }

        var remembered = await ReadUntilRememberedAsync("points", () => reader.CountAsync(1, new FeatureQuery()));
        await transaction.CommitAsync();

        remembered.Should().EndWith($" {ManyPoints}");
        (await reader.CountAsync(1, new FeatureQuery())).Should().Be(ManyPoints + 1);
    }

    [IntegrationTest]
    public async Task CountAsync_WhenEveryScanSeesANewSnapshot_NeverStoresATotal()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);

        for (var scan = 0; scan < 4; scan++)
        {
            (await reader.CountAsync(1, new FeatureQuery())).Should().Be(ManyPoints + scan);
            await fixture.ExecuteAsync($"INSERT INTO {_schema}.points (id, name) VALUES ({6000000 + scan}, 'busy');");
        }

        (await RememberedTotalAsync("points")).Should().BeNull();
    }

    [IntegrationTest]
    public async Task CountAsync_TotalRememberedByAnotherBackend_IsNotTrusted()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);

        var total = await ReadUnderThePlantedSnapshotAsync(
            "points", () => reader.CountAsync(1, new FeatureQuery()), backendOffset: 1);

        total.Should().Be(ManyPoints);
    }

    [IntegrationTest]
    public async Task CountAsync_InsideAnAmbientTransaction_AlwaysScans()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);

        var total = await ReadUnderThePlantedSnapshotAsync("points", async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            return await reader.CountAsync(1, new FeatureQuery());
        });

        total.Should().Be(ManyPoints);
    }

    [IntegrationTest]
    public async Task CountAsync_WholeLargeTable_CanStillScanInParallel()
    {
        await SeedManyPointsAsync();
        await CreateReader("points", Reads.OnePass).CountAsync(1, new FeatureQuery());
        var statement = (await PreparedStatementsAsync()).Single(sql => IsSeparateCount(sql));
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var settings = new NpgsqlCommand(
            "SET LOCAL parallel_setup_cost = 0; SET LOCAL parallel_tuple_cost = 0; SET LOCAL min_parallel_table_scan_size = 0;",
            connection, transaction))
        {
            await settings.ExecuteNonQueryAsync();
        }

        var plan = new List<string>();
        await using (var explain = new NpgsqlCommand($"EXPLAIN {statement}", connection, transaction))
        await using (var lines = await explain.ExecuteReaderAsync())
        {
            while (await lines.ReadAsync())
            {
                plan.Add(lines.GetString(0));
            }
        }

        plan.Should().Contain(line => line.Contains("Gather", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task CountAsync_FilteredRows_NeverReturnTheTableTotal()
    {
        await SeedManyPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);

        var filtered = await ReadUnderThePlantedSnapshotAsync(
            "points", () => reader.CountAsync(1, new FeatureQuery { Where = "id <= 10" }));

        filtered.Should().Be(10);
    }

    [IntegrationTest]
    public async Task CountAsync_SmallTable_IsScannedEveryTime()
    {
        var reader = CreateReader("points", Reads.OnePass);

        for (var scan = 0; scan < 3; scan++)
        {
            (await reader.CountAsync(1, new FeatureQuery())).Should().Be(252);
            (await reader.QueryAsync(1, new FeatureQuery { Limit = 100, Offset = 100 })).TotalCount.Should().Be(252);
        }

        (await RememberedTotalAsync("points")).Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData("view")]
    [InlineData("inherited")]
    [InlineData("row security")]
    public async Task CountAsync_RelationWhoseRowsItsSnapshotDoesNotDecide_IsNeverRemembered(string relation)
    {
        await SeedManyPointsAsync();
        var table = "points";
        switch (relation)
        {
            case "view":
                await fixture.ExecuteAsync($"CREATE VIEW {_schema}.many_points AS SELECT id, name, geom FROM {_schema}.points;");
                table = "many_points";
                break;
            case "inherited":
                await fixture.ExecuteAsync($"CREATE TABLE {_schema}.child_points () INHERITS ({_schema}.points);");
                break;
            default:
                await fixture.ExecuteAsync($"ALTER TABLE {_schema}.points ENABLE ROW LEVEL SECURITY;");
                break;
        }

        var reader = CreateReader(table, Reads.OnePass);

        for (var scan = 0; scan < Attempts; scan++)
        {
            (await reader.CountAsync(1, new FeatureQuery())).Should().Be(ManyPoints);
        }

        (await RememberedTotalAsync(table)).Should().BeNull();
    }

    // The names are wide enough for PostgreSQL to count the rows through an index.
    private Task SeedManyPointsAsync() => fixture.ExecuteAsync($"""
        INSERT INTO {_schema}.points (id, name)
            SELECT 100000 + n, rpad('more ' || n, 200, '.') FROM generate_series(1, {ManyRows}) AS n;
        """);

    private string QualifiedName(string table) => $"\"{_schema}\".\"{table}\"";

    private async Task<string?> RememberedTotalAsync(string table)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT NULLIF(current_setting('honua.table_total_' || to_regclass($1)::oid::text, true), '')", connection);
        command.Parameters.AddWithValue(QualifiedName(table));
        return await command.ExecuteScalarAsync() as string;
    }

    // A session stores a total once two scans in a row see the same snapshot.
    private async Task<string?> ReadUntilRememberedAsync(string table, Func<Task<long>> readTotal)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            (await readTotal()).Should().Be(ManyPoints);
            if (await RememberedTotalAsync(table) is { } remembered)
            {
                return remembered;
            }
        }

        return null;
    }

    private async Task PlantRememberedTotalAsync(string table, int backendOffset = 0)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await PlantTotalAsync(QualifiedName(table), connection, backendOffset);
    }

    // Claims a total for the snapshot of this moment, as the named backend would have stored it.
    private static async Task PlantTotalAsync(
        string qualifiedTable, NpgsqlConnection connection, int backendOffset)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT set_config('honua.table_total_' || to_regclass($1)::oid::text,
                (pg_backend_pid() + $2)::text || ' ' || pg_current_snapshot()::text || ' ' || $3::text, false)
            """,
            connection);
        command.Parameters.AddWithValue(qualifiedTable);
        command.Parameters.AddWithValue(backendOffset);
        command.Parameters.AddWithValue(PlantedTotal);
        await command.ExecuteNonQueryAsync();
    }

    // A read proves a guard only if the planted total was still current when it ran.
    private async Task<long?> ReadUnderThePlantedSnapshotAsync(string table, Func<Task<long>> readTotal, int backendOffset = 0)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await PlantRememberedTotalAsync(table, backendOffset);
            var planted = await RememberedTotalAsync(table);
            var total = await readTotal();
            if (planted == await CurrentlyPlantableTotalAsync(backendOffset))
            {
                return total;
            }
        }

        return null;
    }

    private async Task<string?> CurrentlyPlantableTotalAsync(int backendOffset)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (pg_backend_pid() + $1)::text || ' ' || pg_current_snapshot()::text || ' ' || $2::text", connection);
        command.Parameters.AddWithValue(backendOffset);
        command.Parameters.AddWithValue(PlantedTotal);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<bool> ReadsPlantedTotalAsync(string table, Func<Task<long>> readTotal)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await PlantRememberedTotalAsync(table);
            if (await readTotal() == PlantedTotal)
            {
                return true;
            }
        }

        return false;
    }
}
