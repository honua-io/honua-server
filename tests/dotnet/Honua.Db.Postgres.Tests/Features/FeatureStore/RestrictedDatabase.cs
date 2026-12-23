// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// A database of its own, whose catalog privileges and locks a test can change, read by a role that is no superuser.
internal sealed class RestrictedDatabase : IAsyncDisposable
{
    private const string Password = "restricted-reader";
    private readonly PostgresFixture _fixture;
    private readonly string _connectionString;
    private readonly NpgsqlDataSource _owner;
    private readonly string _role = $"reader_{Guid.NewGuid():N}";

    private RestrictedDatabase(PostgresFixture fixture, string connectionString)
    {
        _fixture = fixture;
        _connectionString = connectionString;
        _owner = NpgsqlDataSource.Create(connectionString);
    }

    // The points table holds 10,252 vacuumed rows, wide enough for PostgreSQL to count them through the index.
    public static async Task<RestrictedDatabase> CreateAsync(PostgresFixture fixture, string schema)
    {
        var database = new RestrictedDatabase(fixture, await fixture.CreateIsolatedDatabaseAsync(nameof(RestrictedDatabase)));
        await database.ExecuteAsync($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.points (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {schema}.points (id, name) SELECT n, rpad('point ' || n, 200, '.') FROM generate_series(1, 10252) AS n;
            CREATE ROLE {database._role} LOGIN PASSWORD '{Password}';
            GRANT USAGE ON SCHEMA {schema} TO {database._role};
            GRANT SELECT ON {schema}.points TO {database._role};
            """);
        await database.VacuumAsync($"{schema}.points");
        return database;
    }

    // An older snapshot elsewhere can keep VACUUM from marking pages visible, and then no index alone answers a count.
    private async Task VacuumAsync(string table)
    {
        await using var isVisible = _owner.CreateCommand(
            $"SELECT relallvisible = relpages FROM pg_catalog.pg_class WHERE oid = '{table}'::regclass");
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await ExecuteAsync($"VACUUM ANALYZE {table};");
            if (await isVisible.ExecuteScalarAsync() is true)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException($"VACUUM did not mark every page of {table} visible.");
    }

    public NpgsqlDataSource CreateSource() => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_connectionString)
    {
        Username = _role,
        Password = Password,
        MaxPoolSize = 2,
        NoResetOnClose = true,
        MaxAutoPrepare = 20,
        AutoPrepareMinUsages = 1
    }.ConnectionString);

    public async Task ExecuteAsync(string sql)
    {
        await using var command = _owner.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    // The lock lasts until the returned connection is disposed.
    public async Task<NpgsqlConnection> LockAsync(string table)
    {
        var connection = await _owner.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"BEGIN; LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE;", connection);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    // The session that holds the lock asks, because a new one could need the locked table itself.
    public static async Task UntilAnotherSessionWaitsAsync(NpgsqlConnection lockHolder)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_catalog.pg_stat_activity WHERE pg_backend_pid() = ANY (pg_blocking_pids(pid)))", lockHolder);
        while (await command.ExecuteScalarAsync(deadline.Token) is not true)
        {
            await Task.Delay(20, deadline.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ExecuteAsync($"DROP OWNED BY {_role};");
        var name = new NpgsqlConnectionStringBuilder(_connectionString).Database!;
        await _owner.DisposeAsync();
        await _fixture.DropDatabaseAsync(name);
        await _fixture.ExecuteAsync($"DROP ROLE {_role};");
    }
}
