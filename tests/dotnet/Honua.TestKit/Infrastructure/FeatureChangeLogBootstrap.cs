// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit.Infrastructure;

// Every edit on a PostgreSQL host writes an outbox row that joins the change-log row of the same
// transaction. Hosts on the shared test database skip migrations, and only the default seed builds the
// change log, so a host whose fixtures use another seed would otherwise start on a database without one.
internal static class FeatureChangeLogBootstrap
{
    private const string BootstrapSchema = "honua_change_log_bootstrap";
    private static readonly SemaphoreSlim _lock = new(1, 1);

    internal static async Task EnsureAsync(PostgresFixture postgres)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await CarriesChangeLogAsync(postgres).ConfigureAwait(false))
            {
                return;
            }

            await postgres.ExecuteAsync($"CREATE SCHEMA IF NOT EXISTS {BootstrapSchema};").ConfigureAwait(false);
            await ServerTestData.SeedAsync(postgres, BootstrapSchema).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task<bool> CarriesChangeLogAsync(PostgresFixture postgres)
    {
        await using var connection = await postgres.GetConnectionAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT to_regclass('honua.feature_change_outbox') IS NOT NULL
               AND to_regclass('honua.sync_generation') IS NOT NULL
               AND to_regprocedure('honua.track_feature_changes()') IS NOT NULL
               AND to_regprocedure('honua.publish_feature_change_prefix()') IS NOT NULL
            """;
        return (bool)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }
}
