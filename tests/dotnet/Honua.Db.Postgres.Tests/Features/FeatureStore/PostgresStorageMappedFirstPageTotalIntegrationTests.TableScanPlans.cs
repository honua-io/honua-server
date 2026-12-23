// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private const string NoIndexScans =
        "SET enable_indexonlyscan = off; SET enable_indexscan = off; SET enable_bitmapscan = off; ";

    private const string FreeParallelWorkers =
        "SET parallel_setup_cost = 0; SET parallel_tuple_cost = 0; SET min_parallel_table_scan_size = 0; SET min_parallel_index_scan_size = 0;";

    [IntegrationTest]
    public async Task QueryAsync_TableNeitherVacuumedNorAnalyzed_KeepsThePlainCount()
    {
        await fixture.ExecuteAsync($"""
            DROP TABLE {_schema}.points CASCADE;
            CREATE TABLE {_schema}.points (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326))
                WITH (autovacuum_enabled = false);
            INSERT INTO {_schema}.points (id, name) SELECT n, 'loaded ' || n FROM generate_series(1, {ManyPoints}) AS n;
            """);
        (await ScalarAsync<int>($"SELECT relpages FROM pg_class WHERE oid = '{_schema}.points'::regclass")).Should().Be(0);

        await AssertNeverSkipsAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_SmallestIndexOnAnExpression_KeepsThePlainCount()
    {
        await SeedManyPointsAsync();
        await fixture.ExecuteAsync($"CREATE INDEX ON {_schema}.points ((id % 2));");
        await VacuumPointsAsync();

        await AssertNeverSkipsAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_SmallerPartialIndex_CountsThroughTheCompleteOne()
    {
        await SeedManyPointsAsync();
        await fixture.ExecuteAsync($"CREATE INDEX ON {_schema}.points (name) WHERE id <= 100;");

        await CreateSkippingReaderOfSeededPointsAsync();

        (await SkippingStatementsAsync()).Should().OnlyContain(sql => sql.Contains("num_nonnulls(rest.\"id\")", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryAsync_PlannerCountsInParallel_KeepsThePlainCount()
    {
        await SeedManyPointsAsync();
        await VacuumPointsAsync();
        await using (var session = await _source.OpenConnectionAsync())
        await using (var settings = new NpgsqlCommand(FreeParallelWorkers, session))
        {
            await settings.ExecuteNonQueryAsync();
        }

        await AssertNeverSkipsAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_CountedIndexDropped_StillReturnsTheExactTotal()
    {
        await SeedManyPointsAsync();
        await fixture.ExecuteAsync($"UPDATE {_schema}.points SET name = 'same';");
        await IndexNamesAsync("points_name");
        var reader = await CreateSkippingReaderOfSeededPointsAsync();
        (await SkippingStatementsAsync()).Should().OnlyContain(sql => sql.Contains("rest.\"name\"", StringComparison.Ordinal));

        await fixture.ExecuteAsync($"DROP INDEX {_schema}.points_name; DELETE FROM {_schema}.points WHERE id <= 3;");

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints - 3);
    }

    [IntegrationTheory]
    [InlineData(NoIndexScans + "SET max_parallel_workers_per_gather = 0;", "Seq Scan")]
    [InlineData(NoIndexScans + FreeParallelWorkers, "Parallel Seq Scan")]
    [InlineData(FreeParallelWorkers, "Gather")]
    public async Task SkippingStatement_UnderAnotherPlan_ReturnsTheExactTotal(string settings, string planNode)
    {
        await CreateSkippingReaderAsync();
        var statement = await SkippingCountAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var apply = new NpgsqlCommand(settings, connection, transaction))
        {
            await apply.ExecuteNonQueryAsync();
        }

        (await ExplainAsync(statement, transaction)).Should().Contain(planNode);
        foreach (var skippedRows in new[] { ManyPoints - 100, ManyPoints - 1, ManyPoints, ManyPoints + 1 })
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            command.Parameters.AddWithValue(skippedRows);
            (await command.ExecuteScalarAsync()).Should().Be(ManyPoints);
        }
    }

    // The scan that skips rows, without the whole count it falls back to.
    private static async Task<string> ExplainAsync(string statement, NpgsqlTransaction transaction)
    {
        var skippingScan = statement[statement.LastIndexOf("FROM (SELECT COUNT(", StringComparison.Ordinal)..];
        await using var explain = new NpgsqlCommand($"EXPLAIN SELECT tail.remaining {skippingScan}", transaction.Connection, transaction);
        explain.Parameters.AddWithValue(ManyPoints - 100);
        await using var lines = await explain.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await lines.ReadAsync())
        {
            plan.Add(lines.GetString(0));
        }

        return string.Join('\n', plan);
    }

    [IntegrationTest]
    public async Task QueryAsync_PlanOfTheCountUnreadable_KeepsThePlainCount()
    {
        await using var database = await RestrictedDatabase.CreateAsync(fixture, _schema);
        await UseSourceAsync(database.CreateSource(sessions: 2));
        await database.ExecuteAsync("REVOKE SELECT ON pg_catalog.pg_am FROM PUBLIC;");

        await AssertNeverSkipsAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_WhileAnotherRequestReadsThePlan_CountsWithoutWaiting()
    {
        await using var database = await RestrictedDatabase.CreateAsync(fixture, _schema);
        await UseSourceAsync(database.CreateSource(sessions: 2));
        _reuseTableTotals = false;
        var reader = CreateReader("points", Reads.OnePass);
        await WarmBothSessionsAsync(reader);
        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);

        Task<long> waiting;
        await using (var blocker = await database.LockAsync("pg_catalog.pg_am"))
        {
            waiting = TotalAsync();
            await RestrictedDatabase.UntilAnotherSessionWaitsAsync(blocker);
            (await TotalAsync().WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(ManyPoints);
            waiting.IsCompleted.Should().BeFalse();
        }

        (await waiting).Should().Be(ManyPoints);

        async Task<long> TotalAsync() => (await reader.QueryAsync(1, LaterPage)).TotalCount;
    }

    [IntegrationTest]
    public async Task QueryAsync_ProbeBehindALock_CountsPlainlyAndDoesNotProbeAgain()
    {
        await using var database = await RestrictedDatabase.CreateAsync(fixture, _schema);
        var reader = await CreateWarmReaderAsync(database);

        await using (await database.LockAsync("pg_catalog.pg_am"))
        {
            var page = await reader.QueryAsync(1, LaterPage).WaitAsync(TimeSpan.FromSeconds(10));
            page.TotalCount.Should().Be(ManyPoints);
        }

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        (await SkippingStatementsAsync()).Should().BeEmpty("the missing answer is remembered");
    }

    [IntegrationTest]
    public async Task QueryAsync_ProbingRequestCancelled_LeavesTheProbeToTheNextRequest()
    {
        await using var database = await RestrictedDatabase.CreateAsync(fixture, _schema);
        var reader = await CreateWarmReaderAsync(database);
        using var cancellation = new CancellationTokenSource();

        await using (var blocker = await database.LockAsync("pg_catalog.pg_am"))
        {
            var cancelled = reader.QueryAsync(1, LaterPage, cancellation.Token);
            await RestrictedDatabase.UntilAnotherSessionWaitsAsync(blocker);
            await cancellation.CancelAsync();
            await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        }

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        (await SkippingStatementsAsync()).Should().NotBeEmpty();
    }

    // Its one session has loaded what planning needs, and the last total is known but not how to scan.
    private async Task<PostgresStorageMappedFeatureReader> CreateWarmReaderAsync(RestrictedDatabase database)
    {
        await UseSourceAsync(database.CreateSource(sessions: 1));
        _reuseTableTotals = false;
        var reader = CreateReader("points", Reads.OnePass);
        for (var read = 0; read < 5; read++)
        {
            await reader.QueryAsync(1, LaterPage with { Where = "id > 0" });
        }

        (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        return reader;
    }

    [IntegrationTest]
    public async Task QueryAsync_SessionAnsweredTheLastTotal_PreparesNoScan()
    {
        await SeedManyPointsAsync();
        await VacuumPointsAsync();
        var reader = CreateReader("points", Reads.OnePass);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var before = await SkippingExecutionsAsync();
            (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
            if (before > 0 && await SkippingExecutionsAsync() == before)
            {
                return;
            }
        }

        Assert.Fail("Every read prepared to scan although its session knew the total.");
    }

    private async Task<long> SkippingExecutionsAsync()
    {
        await using var command = _source.CreateCommand("""
            SELECT COALESCE(SUM(generic_plans + custom_plans), 0)::bigint
            FROM pg_prepared_statements WHERE position('tail.remaining' IN statement) > 0 AND statement NOT LIKE '%pg_prepared_statements%'
            """);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Both sessions of the pool load what planning needs before the catalog is locked. A filtered read
    // leaves no total to skip by.
    private async Task WarmBothSessionsAsync(PostgresStorageMappedFeatureReader reader)
    {
        foreach (var session in new[] { await _source.OpenConnectionAsync(), await _source.OpenConnectionAsync() })
        {
            await session.DisposeAsync();
        }

        var filtered = LaterPage with { Where = "id > 0" };
        for (var read = 0; read < 5; read++)
        {
            await Task.WhenAll(reader.QueryAsync(1, filtered), reader.QueryAsync(1, filtered));
        }
    }

    private async Task UseSourceAsync(NpgsqlDataSource source)
    {
        await _source.DisposeAsync();
        _source = source;
    }

    private async Task AssertNeverSkipsAsync()
    {
        _reuseTableTotals = false;
        var reader = CreateReader("points", Reads.OnePass);
        for (var read = 0; read < 3; read++)
        {
            (await reader.QueryAsync(1, LaterPage)).TotalCount.Should().Be(ManyPoints);
        }

        (await SkippingStatementsAsync()).Should().BeEmpty();
    }
}
