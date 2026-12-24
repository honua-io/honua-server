// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

internal static class VacuumedTable
{
    private const int Attempts = 50;

    // An older snapshot elsewhere can keep VACUUM from marking pages visible, and then no index alone answers a count.
    public static async Task MarkAllVisibleAsync(string connectionString, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var vacuum = new NpgsqlCommand($"VACUUM ANALYZE {table};", connection);
        await using var isVisible = new NpgsqlCommand(
            $"SELECT relallvisible = relpages FROM pg_catalog.pg_class WHERE oid = '{table}'::regclass", connection);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await vacuum.ExecuteNonQueryAsync();
            if (await isVisible.ExecuteScalarAsync() is true)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException($"VACUUM did not mark every page of {table} visible.");
    }
}
