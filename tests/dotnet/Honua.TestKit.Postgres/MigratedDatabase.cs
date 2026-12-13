// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.TestKit;

// A test-owned clone of the migrated template, dropped on dispose. Stores bound to the default
// honua schema see the production tables and no other test's rows.
public sealed class MigratedDatabase : IAsyncDisposable
{
    private readonly PostgresFixture _owner;

    internal MigratedDatabase(PostgresFixture owner, string connectionString)
    {
        _owner = owner;
        ConnectionString = connectionString;
        DataSource = NpgsqlDataSource.Create(connectionString);
    }

    public string ConnectionString { get; }

    public NpgsqlDataSource DataSource { get; }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync().ConfigureAwait(false);
        await _owner.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(ConnectionString).Database!).ConfigureAwait(false);
    }
}
