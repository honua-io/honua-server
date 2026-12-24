// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private const string PrefetchSetting = "pg_catalog.current_setting('effective_io_concurrency')";

    [IntegrationTheory]
    [InlineData("1")]
    [InlineData("16")]
    public async Task FilteredPointMap_SharedDatabase_OverridesPrefetchOnlyBeforePostgreSql18(string session)
    {
        await SetPrefetchAsync(session);
        var overridden = session == "1" && (await PrefetchSessionAsync()).Version < 180000;

        (await ReadPointsWhenPrefetchIsAsync(overridden ? "0" : session)).Should().Equal((49d, 0d));

        (await PrefetchSessionAsync()).Prefetch.Should().Be(session);
    }

    [IntegrationTheory]
    [InlineData("1", "0")]
    [InlineData("16", "16")]
    public async Task FilteredPointMap_PostgreSql17_OverridesOnlySinglePagePrefetch(string session, string scoped)
    {
        await using var database = await UsePostgreSql17Async();
        await SetPrefetchAsync(session);

        (await ReadPointsWhenPrefetchIsAsync(scoped)).Should().Equal((49d, 0d));

        (await PrefetchSessionAsync()).Prefetch.Should().Be(session);
    }

    [IntegrationTest]
    public async Task FilteredPointMap_FailingStatement_RestoresPrefetchOnThePooledConnection()
    {
        await using var database = await UsePostgreSql17Async();
        var before = await PrefetchSessionAsync();

        // Divides by zero only while the override is active.
        var read = () => ReadFilteredPointsAsync(
            $"1 / (CASE WHEN {PrefetchSetting} = '0' THEN 0 ELSE 1 END) = 1", CancellationToken.None);

        (await read.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.DivisionByZero);
        before.Prefetch.Should().Be("1");
        (await PrefetchSessionAsync()).Should().Be(before);
    }

    [IntegrationTest]
    public async Task FilteredPointMap_CancelledStatement_RestoresPrefetchOnThePooledConnection()
    {
        await using var database = await UsePostgreSql17Async();
        var before = await PrefetchSessionAsync();
        using var cancellation = new CancellationTokenSource();

        // Sleeps only while the override is active.
        var read = ReadFilteredPointsAsync(
            $"pg_catalog.pg_sleep(CASE WHEN {PrefetchSetting} = '0' THEN 60 ELSE 0 END) IS NOT NULL", cancellation.Token);
        await WaitUntilSleepingAsync(database, before.Backend);
        await cancellation.CancelAsync();

        await FluentActions.Awaiting(() => read).Should().ThrowAsync<OperationCanceledException>();
        before.Prefetch.Should().Be("1");
        (await PrefetchSessionAsync()).Should().Be(before);
    }

    [IntegrationTest]
    public async Task FilteredPointMap_UnprivilegedRole_CanOverridePrefetch()
    {
        await using var database = await UsePostgreSql17Async();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using (var setup = _source.CreateCommand($"""
            CREATE ROLE map_reader LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE;
            GRANT USAGE ON SCHEMA {_schema} TO map_reader;
            GRANT SELECT ON {_schema}.points TO map_reader;
            """))
        {
            await setup.ExecuteNonQueryAsync();
        }

        await UseSourceAsync(new NpgsqlConnectionStringBuilder(database.GetConnectionString())
        {
            Username = "map_reader",
            Password = password
        });

        (await ReadPointsWhenPrefetchIsAsync("0")).Should().Equal((49d, 0d));
    }

    // The override applies only before PostgreSQL 18, and the shared database can be newer.
    private async Task<PostgreSqlContainer> UsePostgreSql17Async()
    {
        const string image = "mirror.gcr.io/postgis/postgis:17-3.5@sha256:8dfee83d8bd4c2873dc4a233c13ba2799a44f2edb16a0552d58715917fac32ba";
        var database = new PostgreSqlBuilder(image).Build();
        try
        {
            await database.StartAsync();
            await PostgresEndpointProbe.WaitUntilAcceptingAsync(database.GetConnectionString());
            await UseSourceAsync(new NpgsqlConnectionStringBuilder(database.GetConnectionString()));
            await using var seed = _source.CreateCommand($"""
                CREATE EXTENSION IF NOT EXISTS postgis;
                CREATE SCHEMA {_schema};
                CREATE TABLE {_schema}.points (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
                INSERT INTO {_schema}.points VALUES (50, 'point 50', ST_SetSRID(ST_MakePoint(49, 0), 4326));
                """);
            await seed.ExecuteNonQueryAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private async Task UseSourceAsync(NpgsqlConnectionStringBuilder settings)
    {
        settings.MaxPoolSize = 1;
        settings.NoResetOnClose = true;
        settings.MaxAutoPrepare = 20;
        settings.AutoPrepareMinUsages = 1;
        await _source.DisposeAsync();
        _source = NpgsqlDataSource.Create(settings.ConnectionString);
    }

    private async Task SetPrefetchAsync(string value)
    {
        await using var set = _source.CreateCommand($"SET effective_io_concurrency = {value}");
        await set.ExecuteNonQueryAsync();
    }

    private async Task<(int Backend, int Version, string Prefetch)> PrefetchSessionAsync()
    {
        await using var command = _source.CreateCommand(
            $"SELECT pg_backend_pid(), current_setting('server_version_num')::int, {PrefetchSetting}");
        await using var row = await command.ExecuteReaderAsync();
        (await row.ReadAsync()).Should().BeTrue();
        return (row.GetInt32(0), row.GetInt32(1), row.GetString(2));
    }

    private Task<List<(double X, double Y)>> ReadPointsWhenPrefetchIsAsync(string value) =>
        ReadFilteredPointsAsync($"{PrefetchSetting} = '{value}'", CancellationToken.None);

    private async Task<List<(double X, double Y)>> ReadFilteredPointsAsync(string condition, CancellationToken cancellationToken)
    {
        var query = Viewport(49, 4) with
        {
            ExcludeAttributes = true,
            Limit = null,
            SqlFilter = new SqlFragment($"\"name\" = @p0 AND {condition}", ["point 50"])
        };
        var points = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(8, _ => throw new InvalidOperationException(), (x, y) => points.Add((x, y)));
        await foreach (var count in CreateReader("points", Reads.OnePass).StreamRasterPointBatchesAsync(query, batch, cancellationToken))
        {
            count.Should().Be(1);
        }

        return points;
    }

    private static async Task WaitUntilSleepingAsync(PostgreSqlContainer database, int backend)
    {
        await using var observer = NpgsqlDataSource.Create(database.GetConnectionString());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using var command = observer.CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1 AND wait_event = 'PgSleep')");
            command.Parameters.AddWithValue(backend);
            if (await command.ExecuteScalarAsync(deadline.Token) is true)
            {
                return;
            }

            await Task.Delay(20, deadline.Token);
        }
    }
}
