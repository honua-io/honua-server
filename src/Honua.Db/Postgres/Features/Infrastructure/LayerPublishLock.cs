// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Serializes writers that publish a table as a layer with writers that drop it while no layer uses it.
internal sealed record LayerPublishLock(string LayersTable, string Schema, string Table)
{
    public async Task AcquireAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT pg_advisory_xact_lock(
                hashtextextended('{LayersTable}:' || lower(@schema) || '.' || lower(@table), 0));
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", Schema);
        command.Parameters.AddWithValue("@table", Table);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }
}
