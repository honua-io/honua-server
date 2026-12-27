// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed record ImportSourceScope(string Table, string Collection, string Signature);

internal readonly record struct ImportSourceScopeWrite(
    NpgsqlTransaction Transaction, string SchemaName, ImportSourceScope Scope);

// Records which remote collection filled each imported table. Every import target schema has its own table of records.
internal static class ImportSourceScopes
{
    internal static string QualifiedTable(string schemaName)
        => $"{SqlIdentifier.QuoteIdentifier(schemaName)}.ogc_api_features_import_scopes";

    // The lock keeps two first imports from creating the table at the same time.
    internal static string CreateSql(string schemaName)
        => $"""
            SELECT pg_advisory_xact_lock(hashtextextended('import-source-scopes', 0));
            CREATE TABLE IF NOT EXISTS {QualifiedTable(schemaName)} (
                table_name text PRIMARY KEY,
                collection_id text NOT NULL,
                scope_signature text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now()
            );
            """;

    internal static async Task EnsureCreatedAsync(NpgsqlConnection connection, string schemaName, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CreateSql(schemaName), connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // A record whose table was dropped is left out, so it does not reserve the name. The table filled last comes first.
    internal static async Task<IReadOnlyList<ImportSourceScope>> ReadAsync(
        NpgsqlConnection connection, string schemaName, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT table_name, collection_id, scope_signature
              FROM {QualifiedTable(schemaName)}
             WHERE to_regclass(format('%I.%I', @schema::text, table_name)) IS NOT NULL
             ORDER BY recorded_at DESC, table_name;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", schemaName);
        var scopes = new List<ImportSourceScope>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                scopes.Add(new ImportSourceScope(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            return [];
        }

        return scopes;
    }

    internal static async Task RecordAsync(ImportSourceScopeWrite write, CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {QualifiedTable(write.SchemaName)} (table_name, collection_id, scope_signature)
            VALUES (@table, @collection, @signature)
            ON CONFLICT (table_name) DO UPDATE SET
                collection_id = EXCLUDED.collection_id,
                scope_signature = EXCLUDED.scope_signature,
                recorded_at = now();
            """;
        await using var command = new NpgsqlCommand(sql, write.Transaction.Connection, write.Transaction);
        command.Parameters.AddWithValue("table", write.Scope.Table);
        command.Parameters.AddWithValue("collection", write.Scope.Collection);
        command.Parameters.AddWithValue("signature", write.Scope.Signature);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
