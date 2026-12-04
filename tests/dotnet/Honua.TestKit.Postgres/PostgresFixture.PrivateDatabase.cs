// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.TestKit;

public sealed partial class PostgresFixture
{
    // Each call replays every embedded migration into an already migrated honua schema. Deferred
    // constraint triggers left in place would queue events on the replayed row writes, and a later
    // ALTER TABLE in the same transaction then fails; the migrations that own them create them again.
    private const string ReplayPreparationScriptName = "000_DropReplayedConstraintTriggers.sql";
    private const string ReplayPreparationSql = """
        DO $$
        DECLARE replayed record;
        BEGIN
            FOR replayed IN
                SELECT trigger_row.tgname AS trigger_name, table_row.relname AS table_name
                FROM pg_trigger trigger_row
                JOIN pg_class table_row ON table_row.oid = trigger_row.tgrelid
                JOIN pg_namespace schema_row ON schema_row.oid = table_row.relnamespace
                WHERE schema_row.nspname = 'honua' AND trigger_row.tgconstraint <> 0 AND NOT trigger_row.tgisinternal
            LOOP
                EXECUTE format('DROP TRIGGER %I ON honua.%I', replayed.trigger_name, replayed.table_name);
            END LOOP;
        END $$;
        """;

    private static int _sharedAttachmentTablesReported;
    private string? _privateDatabaseName;

    public bool UsesPrivateDatabase => !string.Equals(_connectionString, SharedState.SharedConnectionString, StringComparison.Ordinal);

    // Tests that migrate or publish into the honua schema change it for every other test on the
    // shared database. A private database gives them the same bootstrap without that reach.
    public async Task InitializePrivateDatabaseAsync(string ownerName)
    {
        if (_privateDatabaseName is not null)
        {
            return;
        }

        await InitializeAsync().ConfigureAwait(false);
        var connectionString = await CreateIsolatedDatabaseAsync(ownerName).ConfigureAwait(false);
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        var privateDataSource = NpgsqlDataSource.Create(connectionString);
        try
        {
            await ExecuteWithInitializationRetryAsync(() => ApplySharedBootstrapSqlAsync(privateDataSource)).ConfigureAwait(false);
        }
        catch
        {
            await privateDataSource.DisposeAsync().ConfigureAwait(false);
            await DropDatabaseAsync(databaseName).ConfigureAwait(false);
            throw;
        }

        _privateDatabaseName = databaseName;
        _connectionString = connectionString;
        DataSource = privateDataSource;
    }

    // A host and a store harness in one test reach the same private database this way.
    public async Task InitializeOnDatabaseOfAsync(PostgresFixture owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        await InitializeAsync().ConfigureAwait(false);
        _connectionString = owner.ConnectionString;
        DataSource = owner.DataSource;
    }

    private async Task ReleasePrivateDatabaseAsync()
    {
        if (_privateDatabaseName is not { } databaseName)
        {
            return;
        }

        _privateDatabaseName = null;
        await DataSource.DisposeAsync().ConfigureAwait(false);
        _connectionString = SharedState.SharedConnectionString;
        DataSource = SharedState.SharedDataSource!;
        await DropDatabaseAsync(databaseName).ConfigureAwait(false);
    }

    // Every fixture schema on the shared database owns its attachment tables. Attachment tables in
    // honua make a second authority beside each of them, and attachment writes then fail. The first
    // fixture to see them fails; the rest of the run already fails on the attachment writes.
    public async Task RefuseSharedHonuaAttachmentTablesAsync()
    {
        if (UsesPrivateDatabase || _connectionString is null)
        {
            return;
        }

        await using var command = DataSource.CreateCommand("SELECT to_regclass('honua.attachments') IS NOT NULL;");
        if (await command.ExecuteScalarAsync().ConfigureAwait(false) is true
            && Interlocked.Exchange(ref _sharedAttachmentTablesReported, 1) == 0)
        {
            throw new InvalidOperationException(
                "The shared test database has attachment tables in the honua schema. A test published or migrated " +
                "into honua on the shared database; give it a private database with WebAppFixture.UsePrivateDatabase.");
        }
    }

    private void RefuseSharedDatabaseMigration(string connectionString)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        var shared = new NpgsqlConnectionStringBuilder(SharedState.SharedConnectionString);
        if (string.Equals(target.Host, shared.Host, StringComparison.OrdinalIgnoreCase)
            && target.Port == shared.Port
            && string.Equals(target.Database, shared.Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Embedded migrations change the honua schema that every test on the shared database reads. " +
                "Run them in a private database: PostgresFixture.InitializePrivateDatabaseAsync or WebAppFixture.UsePrivateDatabase.");
        }
    }
}
