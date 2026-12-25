// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

// Connections with one-second limits, so an import that keeps the serving limits fails within the test.
internal sealed class ServingTimeoutsConnectionProvider(string connectionString) : IAdoNetDatabaseConnectionProvider
{
    public string GetConnectionString() => new NpgsqlConnectionStringBuilder(connectionString)
    {
        SearchPath = "honua,public",
        CommandTimeout = 1,
        Options = "-c statement_timeout=1000 -c idle_in_transaction_session_timeout=1000"
    }.ConnectionString;

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken);
        return (connection, await connection.BeginTransactionAsync(isolationLevel, cancellationToken));
    }

    public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
        => operation();

    public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
        => operation();
}

// Makes every index build in one schema take longer than the serving limits.
internal sealed class SlowIndexBuilds : IAsyncDisposable
{
    private readonly PostgresFixture _fixture;
    private readonly string _name = $"slow_index_{Guid.NewGuid():N}";
    private readonly string _schema;

    private SlowIndexBuilds(PostgresFixture fixture, string schema) => (_fixture, _schema) = (fixture, schema);

    public static async Task<SlowIndexBuilds> InSchemaAsync(PostgresFixture fixture, string schema)
    {
        var slow = new SlowIndexBuilds(fixture, schema);
        await slow.ExecuteAsync($"""
            CREATE FUNCTION public.{slow._name}() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF position('{schema}' IN current_query()) > 0 THEN
                    PERFORM pg_sleep(2);
                END IF;
            END;
            $$;
            CREATE EVENT TRIGGER {slow._name} ON ddl_command_start WHEN TAG IN ('CREATE INDEX')
                EXECUTE FUNCTION public.{slow._name}();
            """);
        return slow;
    }

    public async Task WaitUntilBuildingAsync()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event = 'PgSleep' AND position(@schema IN query) > 0)", connection);
        command.Parameters.AddWithValue("schema", _schema);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await command.ExecuteScalarAsync(timeout.Token) is not true)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
        => await ExecuteAsync($"DROP EVENT TRIGGER {_name}; DROP FUNCTION public.{_name}();");

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
