// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// A table counts as imported while the import registry records it under its current relation, so a table that only
// shares the name of an earlier import is never dropped. The importer's session lock, which imports and publishes
// also take, keeps either from running while the table is checked and dropped. A schema publishing would refuse is
// treated as absent.
internal sealed class PostgresImportedTableDeletionService(
    PostgresSchemaConfiguration schemaConfiguration, ISchemaContext? schemaContext) : IImportedTableDeletionService
{
    private string MetadataSchema => schemaConfiguration.MetadataSchema;

    public async Task<ImportedTableDeletionResult> DeleteAsync(
        string connectionString, string schema, string table, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        var target = new ImportedTableDeletionResult { Schema = schema, Table = table, Outcome = ImportedTableDeletionOutcome.NotFound };
        if (!CommittedSinkSchemaGate.Allows(schemaConfiguration, schemaContext?.CurrentSchema, schema))
        {
            return target;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var importLock = await ImportedDatasetSpatialMetadata
            .TryAcquireSessionLockAsync(connection, (schema, table), cancellationToken).ConfigureAwait(false);
        if (importLock is null)
        {
            return target with { Outcome = ImportedTableDeletionOutcome.Busy };
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await ReadTableOidAsync(transaction, schema, table, cancellationToken).ConfigureAwait(false) is not { } tableOid)
        {
            return target;
        }

        if (!await ImportedDatasetSpatialMetadata.IsAvailableAsync(connection, transaction, MetadataSchema, cancellationToken).ConfigureAwait(false)
            || !await IsRegisteredImportAsync(transaction, (schema, table, tableOid), cancellationToken).ConfigureAwait(false))
        {
            return target with { Outcome = ImportedTableDeletionOutcome.NotImported };
        }

        var references = await ReadReferencesAsync(transaction, (schema, table, tableOid), cancellationToken).ConfigureAwait(false);
        if (references.Count > 0)
        {
            return target with { Outcome = ImportedTableDeletionOutcome.InUse, References = references };
        }

        try
        {
            await DropTableAsync(transaction, schema, table, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
        {
            return target with { Outcome = ImportedTableDeletionOutcome.InUse };
        }

        await ImportedDatasetSpatialMetadata.DeleteAsync(transaction, (MetadataSchema, schema, table), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return target with { Outcome = ImportedTableDeletionOutcome.Deleted };
    }

    private static async Task<uint?> ReadTableOidAsync(
        NpgsqlTransaction transaction, string schema, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT c.oid
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p')
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is uint oid ? oid : null;
    }

    private async Task<bool> IsRegisteredImportAsync(
        NpgsqlTransaction transaction, (string Schema, string Table, uint Oid) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {ImportedDatasetSpatialMetadata.RegistryTable(MetadataSchema)}
                WHERE schema_name = @schema AND table_name = @table AND relation_oid = @oid)
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        command.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, target.Oid);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    // A source-backed Layer names the table, a managed copy records it as its source, and a Layer of one geometry
    // type reads a view over it.
    private async Task<IReadOnlyList<ImportedTableReference>> ReadReferencesAsync(
        NpgsqlTransaction transaction, (string Schema, string Table, uint Oid) target, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", MetadataSchema);
        await using (var catalog = new NpgsqlCommand("SELECT to_regclass(@layers) IS NOT NULL", transaction.Connection, transaction))
        {
            catalog.Parameters.AddWithValue("layers", layersTable);
            if (await catalog.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return [];
            }
        }

        await using var command = new NpgsqlCommand($"""
            SELECT layer.layer_id, layer.layer_name
            FROM {layersTable} AS layer
            WHERE (layer.table_schema = @schema AND layer.table_name = @table)
               OR (layer.storage_options->>'sourceSchema' = @schema AND layer.storage_options->>'sourceTable' = @table)
               OR EXISTS (
                    SELECT 1
                    FROM pg_catalog.pg_depend dependency
                    JOIN pg_catalog.pg_rewrite rewrite ON rewrite.oid = dependency.objid
                    JOIN pg_catalog.pg_class view_class ON view_class.oid = rewrite.ev_class
                    JOIN pg_catalog.pg_namespace view_schema ON view_schema.oid = view_class.relnamespace
                    WHERE dependency.classid = 'pg_catalog.pg_rewrite'::regclass
                      AND dependency.refobjid = @oid
                      AND view_schema.nspname = layer.table_schema
                      AND view_class.relname = layer.table_name)
            ORDER BY layer.layer_id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        command.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, target.Oid);
        var references = new List<ImportedTableReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add(new ImportedTableReference(reader.GetInt32(0), reader.GetString(1)));
        }

        return references;
    }

    private static async Task DropTableAsync(
        NpgsqlTransaction transaction, string schema, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"DROP TABLE {Qualified(schema, table)} RESTRICT", transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Qualified(string schema, string table)
        => $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}";
}
