// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Core.Features.Import.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal static class ImportTableOwnership
{
    internal const string Marker = "honua:import-owned:v1";

    internal static string MarkSql(string schema, string table)
        => $"COMMENT ON TABLE {SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)} IS '{Marker}';";

    // Call within the same transaction as the subsequent DROP/rename. The lock
    // prevents another session replacing the checked relation before destruction.
    internal static async Task<bool> AssertOwnedAsync(NpgsqlConnection connection, string schema, string table,
        CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(connection, schema, table, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await using var guard = new NpgsqlCommand(
            $"LOCK TABLE {SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)} IN EXCLUSIVE MODE; " +
            "SELECT obj_description(to_regclass(@relation), 'pg_class')", connection);
        guard.Parameters.AddWithValue("relation", $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}");
        if (await guard.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string marker || marker != Marker)
        {
            throw new ImportTableOwnershipException(schema, table);
        }

        return true;
    }

    internal static async Task AssertExistingOwnedAsync(NpgsqlConnection connection, string schema, string table,
        CancellationToken cancellationToken)
    {
        if (!await AssertOwnedAsync(connection, schema, table, cancellationToken).ConfigureAwait(false))
        {
            throw new ImportTableOwnershipException(schema, table);
        }
    }

    // Lock-free pre-download fail-fast check; the swap transaction still calls AssertOwnedAsync after taking the advisory lock.
    internal static async Task AssertExistingOwnedWithoutLockAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var check = new NpgsqlCommand(
            "SELECT obj_description(to_regclass(@relation), 'pg_class')", connection);
        var quoted = $"{SqlIdentifier.QuoteIdentifier(target.Schema)}.{SqlIdentifier.QuoteIdentifier(target.Table)}";
        check.Parameters.AddWithValue("relation", quoted);
        if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string marker || marker != Marker)
        {
            throw new ImportTableOwnershipException(target.Schema, target.Table);
        }
    }

    internal static async Task<bool> ExistsAsync(NpgsqlConnection connection, string schema, string table,
        CancellationToken cancellationToken)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass(@relation) IS NOT NULL", connection);
        exists.Parameters.AddWithValue("relation", $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}");
        return await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
