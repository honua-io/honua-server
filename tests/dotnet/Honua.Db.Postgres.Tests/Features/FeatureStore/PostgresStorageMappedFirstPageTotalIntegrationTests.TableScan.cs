// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private static readonly FeatureQuery LaterPage = new() { Limit = 100, Offset = 100 };

    [IntegrationTheory]
    [InlineData(null, 0)]
    [InlineData(0, 1)]
    [InlineData(100, 0)]
    [InlineData(10_000, 0)]
    public async Task QueryAsync_PageOfAVacuumedTable_SkipsRowsUpToItsLastTotal(int? offset, int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        await SeedManyPointsAsync();
        var reader = await CreateScanningReaderAsync();
        var query = LaterPage with { Offset = offset };

        var first = await reader.QueryAsync(1, query);
        (await SkippingStatementsAsync()).Should().BeEmpty("no total is known yet");
        var second = await reader.QueryAsync(1, query);

        (await SkippingStatementsAsync()).Should().ContainSingle();
        first.TotalCount.Should().Be(ManyPoints);
        AssertSameResult(second, first);
    }

    [IntegrationTheory]
    [InlineData("id = 5000000")]
    [InlineData("id > 109950")]
    [InlineData("id % 2 = 0")]
    [InlineData("id > 100")]
    [InlineData("true")]
    public async Task QueryAsync_RowsDeletedWithoutVacuum_AreNotCounted(string deleted)
    {
        var reader = await CreateSkippingReaderAsync();

        await fixture.ExecuteAsync($"DELETE FROM {_schema}.points WHERE {deleted};");

        var expected = await ScalarAsync<long>($"SELECT count(*) FROM {_schema}.points");
        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(expected);
        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(expected);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(20_000)]
    public async Task QueryAsync_RowsInsertedAfterTheLastTotal_AreCounted(int inserted)
    {
        var reader = await CreateSkippingReaderAsync();

        await fixture.ExecuteAsync(
            $"INSERT INTO {_schema}.points (id, name) SELECT 5000000 + n, 'late' FROM generate_series(1, {inserted}) AS n;");

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints + inserted);
    }

    [IntegrationTest]
    public async Task QueryAsync_RowsOfAnOpenTransaction_AreSkippedUntilItCommits()
    {
        var reader = await CreateSkippingReaderAsync();
        await using var writer = new NpgsqlConnection(fixture.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var change = new NpgsqlCommand(
            $"DELETE FROM {_schema}.points WHERE id <= 5; INSERT INTO {_schema}.points (id, name) VALUES (5000000, 'pending');",
            writer, transaction))
        {
            await change.ExecuteNonQueryAsync();
        }

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        await transaction.CommitAsync();
        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints - 4);
    }

    [IntegrationTest]
    public async Task QueryAsync_WhileRowsAreReplaced_NeverReportsAPartialChange()
    {
        var reader = await CreateSkippingReaderAsync();
        using var stop = new CancellationTokenSource();
        var writes = ReplaceRowsUntilAsync(stop.Token);

        try
        {
            for (var read = 0; read < 100; read++)
            {
                (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
            }
        }
        finally
        {
            await stop.CancelAsync();
        }

        (await writes).Should().BePositive();
    }

    [IntegrationTest]
    public async Task QueryAsync_NullsInTheSmallestIndex_CountAsRows()
    {
        await SeedManyPointsAsync();
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.points ALTER COLUMN name DROP NOT NULL;
            UPDATE {_schema}.points SET name = NULL WHERE id > 100;
            """);
        await IndexNamesAsync("points_name");
        var reader = await CreateSkippingReaderOfSeededPointsAsync();

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        (await SkippingStatementsAsync()).Should().OnlyContain(sql => sql.Contains("num_nonnulls(rest.\"name\")", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryAsync_FilteredRows_AreNeverSkipped()
    {
        var reader = await CreateSkippingReaderAsync();
        var known = await SkippingStatementsAsync();

        var secured = await reader.QueryAsync(1, LaterPage with { EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [100_000L]) });
        var filtered = await reader.QueryAsync(1, LaterPage with { Where = "id <= 250" });

        secured.TotalCount.Should().Be(ManyRows);
        filtered.TotalCount.Should().Be(250);
        (await SkippingStatementsAsync()).Should().Equal(known);
    }

    [IntegrationTest]
    public async Task SkippingStatement_UnderRowSecurity_CountsOnlyPermittedRows()
    {
        await CreateSkippingReaderAsync();
        var statement = await SkippingCountAsync();
        var role = $"reader_{Guid.NewGuid():N}";
        await fixture.ExecuteAsync($"""
            CREATE ROLE {role};
            GRANT USAGE ON SCHEMA {_schema} TO {role};
            GRANT SELECT ON {_schema}.points TO {role};
            ALTER TABLE {_schema}.points ENABLE ROW LEVEL SECURITY;
            CREATE POLICY permitted ON {_schema}.points FOR SELECT TO {role} USING (id <= 100200);
            """);

        try
        {
            (await CountAsRoleAsync(statement, role, skippedRows: 400)).Should().Be(452);
            (await CountAsRoleAsync(statement, role, skippedRows: 452)).Should().Be(452);
            (await CountAsRoleAsync(statement, role, skippedRows: 10_150)).Should().Be(452);
        }
        finally
        {
            await fixture.ExecuteAsync($"DROP POLICY permitted ON {_schema}.points; DROP OWNED BY {role}; DROP ROLE {role};");
        }
    }

    [IntegrationTheory]
    [InlineData("not vacuumed")]
    [InlineData("smaller index on two columns")]
    [InlineData("inherited")]
    [InlineData("narrower than its index")]
    public async Task QueryAsync_TableASkipWouldNotHelp_KeepsThePlainCount(string reason)
    {
        await SeedManyPointsAsync();
        await fixture.ExecuteAsync(reason switch
        {
            "not vacuumed" => $"ALTER TABLE {_schema}.points SET (autovacuum_enabled = false);",
            "inherited" => $"CREATE TABLE {_schema}.child_points () INHERITS ({_schema}.points);",
            "narrower than its index" => $"UPDATE {_schema}.points SET name = '';",
            _ => $"""
                UPDATE {_schema}.points SET name = 'same';
                CREATE INDEX ON {_schema}.points (name, name);
                """
        });
        if (reason != "not vacuumed")
        {
            await fixture.ExecuteAsync($"VACUUM (FULL, ANALYZE) {_schema}.points;");
            await VacuumPointsAsync();
        }

        _reuseTableTotals = false;
        var reader = CreateReader("points", Reads.OnePass);
        for (var read = 0; read < 3; read++)
        {
            (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        }

        (await SkippingStatementsAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task QueryAsync_TotalsNotReused_ScansUnderAnUnchangedSnapshot()
    {
        var reader = await CreateSkippingReaderAsync();

        (await ReadsPlantedTotalAsync("points", async () => (await reader.QueryAsync(1, LaterPage)).TotalCount)).Should().BeFalse();
    }

    // Totals are not remembered on the session, so every read scans.
    private async Task<PostgresStorageMappedFeatureReader> CreateScanningReaderAsync()
    {
        await VacuumPointsAsync();
        _reuseTableTotals = false;
        return CreateReader("points", Reads.OnePass);
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateSkippingReaderAsync()
    {
        await SeedManyPointsAsync();
        return await CreateSkippingReaderOfSeededPointsAsync();
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateSkippingReaderOfSeededPointsAsync()
    {
        var reader = await CreateScanningReaderAsync();
        await ReadUntilSkippingAsync(reader);
        return reader;
    }

    // A transaction still open elsewhere in the database can keep VACUUM from marking pages visible.
    private async Task VacuumPointsAsync()
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await fixture.ExecuteAsync($"VACUUM ANALYZE {_schema}.points;");
            if (await ScalarAsync<bool>($"SELECT relallvisible = relpages FROM pg_class WHERE oid = '{_schema}.points'::regclass"))
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("VACUUM did not mark every page of the table visible.");
    }

    // PostgreSQL does not yet use an index built over row versions that an older transaction can still see.
    private async Task IndexNamesAsync(string index)
    {
        await VacuumPointsAsync();
        await fixture.ExecuteAsync($"CREATE INDEX {index} ON {_schema}.points (name);");
    }

    private async Task ReadUntilSkippingAsync(PostgresStorageMappedFeatureReader reader)
    {
        for (var read = 0; read < 2; read++)
        {
            (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        }

        (await SkippingStatementsAsync()).Should().NotBeEmpty();
    }

    private async Task<List<string>> SkippingStatementsAsync() =>
        (await PreparedStatementsAsync()).FindAll(sql => sql.Contains("tail.remaining", StringComparison.Ordinal));

    private async Task<string> SkippingCountAsync()
    {
        SetAdmissionPressure(0);
        await CreateReader("points", Reads.OnePass).QueryAsync(1, new FeatureQuery { Limit = 100 });
        return (await SkippingStatementsAsync()).Single(sql => sql.StartsWith("SELECT CASE", StringComparison.Ordinal));
    }

    private async Task<long> CountAsRoleAsync(string statement, string role, long skippedRows)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var settings = new NpgsqlCommand($"SET LOCAL ROLE {role};", connection, transaction))
        {
            await settings.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(statement, connection, transaction);
        command.Parameters.AddWithValue(skippedRows);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // Every transaction deletes as many rows as it inserts, so each snapshot holds the same total.
    private async Task<int> ReplaceRowsUntilAsync(CancellationToken stop)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        var replaced = 0;
        while (!stop.IsCancellationRequested)
        {
            await using var command = new NpgsqlCommand($"""
                WITH gone AS (
                    DELETE FROM {_schema}.points WHERE id IN (SELECT id FROM {_schema}.points WHERE id > 250 ORDER BY random() LIMIT 40)
                    RETURNING id)
                INSERT INTO {_schema}.points (id, name) SELECT id + 1000000, 'moved' FROM gone;
                """, connection);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
            replaced++;
        }

        return replaced;
    }
}
