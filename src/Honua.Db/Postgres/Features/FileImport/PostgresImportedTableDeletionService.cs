// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Admin;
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
    private sealed record ImportedTable(string Schema, string Table, uint Oid);

    private string MetadataSchema => schemaConfiguration.MetadataSchema;

    public async Task<ImportedTableDeletionResult> DeleteAsync(
        ImportedTableDeletionRequest request, CancellationToken cancellationToken = default)
    {
        var target = CreateTarget(request);
        if (!MayHoldImports(request.Schema))
        {
            return target;
        }

        await using var connection = new NpgsqlConnection(request.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var importLock = await ImportedDatasetSpatialMetadata
            .TryAcquireSessionLockAsync(connection, (request.Schema, request.Table), cancellationToken).ConfigureAwait(false);
        return importLock is null
            ? target with { Outcome = ImportedTableDeletionOutcome.Busy }
            : await DeleteUnderImportLockAsync(connection, target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImportedTableDeletionResult?> FindRefusalAsync(
        ImportedTableDeletionRequest request, CancellationToken cancellationToken = default)
    {
        var target = CreateTarget(request);
        if (!MayHoldImports(request.Schema))
        {
            return target;
        }

        await using var connection = new NpgsqlConnection(request.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        return (await InspectAsync(transaction, target, cancellationToken).ConfigureAwait(false)).Refusal;
    }

    private bool MayHoldImports(string schema)
        => CommittedSinkSchemaGate.Allows(schemaConfiguration, schemaContext?.CurrentSchema, schema);

    private static ImportedTableDeletionResult CreateTarget(ImportedTableDeletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Table);
        return new ImportedTableDeletionResult
        {
            Schema = request.Schema,
            Table = request.Table,
            Outcome = ImportedTableDeletionOutcome.NotFound,
        };
    }

    private async Task<(ImportedTable? Table, ImportedTableDeletionResult? Refusal)> InspectAsync(
        NpgsqlTransaction transaction, ImportedTableDeletionResult target, CancellationToken cancellationToken)
    {
        if (await ReadTableOidAsync(transaction, target, cancellationToken).ConfigureAwait(false) is not { } tableOid)
        {
            return (null, target);
        }

        var table = new ImportedTable(target.Schema, target.Table, tableOid);
        if (!await IsRegisteredImportAsync(transaction, table, cancellationToken).ConfigureAwait(false))
        {
            return (table, target with { Outcome = ImportedTableDeletionOutcome.NotImported });
        }

        return await ReadUseAsync(transaction, table, cancellationToken).ConfigureAwait(false) is { } use
            ? (table, target with
            {
                Outcome = ImportedTableDeletionOutcome.InUse,
                References = use.References,
                DependentObjects = use.DependentObjects
            })
            : (table, null);
    }

    private async Task<ImportedTableDeletionResult> DeleteUnderImportLockAsync(
        NpgsqlConnection connection, ImportedTableDeletionResult target, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (table, refusal) = await InspectAsync(transaction, target, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!await DropWithFamilyViewsAsync(transaction, table!, cancellationToken).ConfigureAwait(false))
        {
            return target with { Outcome = ImportedTableDeletionOutcome.InUse };
        }

        await ImportedDatasetSpatialMetadata.DeleteAsync(transaction, (MetadataSchema, target.Schema, target.Table), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return target with { Outcome = ImportedTableDeletionOutcome.Deleted };
    }

    private sealed record TableUse(IReadOnlyList<ImportedTableReference> References, IReadOnlyList<string> DependentObjects);

    private async Task<TableUse?> ReadUseAsync(NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        var references = await ReadReferencesAsync(transaction, table, cancellationToken).ConfigureAwait(false);
        if (references.Count > 0)
        {
            return new TableUse(references, []);
        }

        var dependents = await ReadDependentObjectsAsync(transaction, table, cancellationToken).ConfigureAwait(false);
        return dependents.Count > 0 ? new TableUse([], dependents) : null;
    }

    // No Layer reads them any more, so the per-geometry-type views Honua created over the table go with it.
    private static async Task<bool> DropWithFamilyViewsAsync(
        NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        await GeometryFamilyViews.DetachAsync(
            new GeometryFamilyViews.TableScope
            {
                Connection = transaction.Connection!,
                Transaction = transaction,
                Schema = table.Schema,
                Table = table.Table,
            },
            cancellationToken).ConfigureAwait(false);
        return await TryDropTableAsync(transaction, table, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<uint?> ReadTableOidAsync(
        NpgsqlTransaction transaction, ImportedTableDeletionResult target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT c.oid
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p')
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is uint oid ? oid : null;
    }

    private async Task<bool> IsRegisteredImportAsync(
        NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        if (!await ImportedDatasetSpatialMetadata.IsAvailableAsync(transaction.Connection!, transaction, MetadataSchema, cancellationToken)
                .ConfigureAwait(false))
        {
            return false;
        }

        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {ImportedDatasetSpatialMetadata.RegistryTable(MetadataSchema)}
                WHERE schema_name = @schema AND table_name = @table AND relation_oid = @oid)
            """, transaction.Connection, transaction);
        AddTable(command, table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    // A source-backed Layer names the table, a managed copy records it as its source, and a Layer of one geometry
    // type reads a view over it.
    private async Task<IReadOnlyList<ImportedTableReference>> ReadReferencesAsync(
        NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", MetadataSchema);
        if (!await RelationExistsAsync(transaction, layersTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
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
        AddTable(command, table);
        return await ReadReferenceRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    // Views over the table, directly or through other views (Honua's family views excepted), and tables whose
    // foreign keys reference it; DROP ... RESTRICT refuses either.
    private const string DependentObjectsSql = """
    WITH RECURSIVE dependent_view(oid) AS (
        SELECT rewrite.ev_class
        FROM pg_catalog.pg_depend dependency
        JOIN pg_catalog.pg_rewrite rewrite ON rewrite.oid = dependency.objid
        WHERE dependency.classid = 'pg_catalog.pg_rewrite'::regclass
          AND dependency.refobjid = @oid
          AND rewrite.ev_class <> @oid
        UNION
        SELECT rewrite.ev_class
        FROM dependent_view
        JOIN pg_catalog.pg_depend dependency ON dependency.refobjid = dependent_view.oid
        JOIN pg_catalog.pg_rewrite rewrite ON rewrite.oid = dependency.objid
        WHERE dependency.classid = 'pg_catalog.pg_rewrite'::regclass
          AND rewrite.ev_class <> dependent_view.oid
    )
    SELECT format('%I.%I', dependent_schema.nspname, dependent.relname) AS name
    FROM dependent_view
    JOIN pg_catalog.pg_class dependent ON dependent.oid = dependent_view.oid
    JOIN pg_catalog.pg_namespace dependent_schema ON dependent_schema.oid = dependent.relnamespace
    WHERE COALESCE(pg_catalog.obj_description(dependent.oid, 'pg_class'), '') NOT LIKE @familyMarker
    UNION
    SELECT format('%I.%I', dependent_schema.nspname, dependent.relname)
    FROM pg_catalog.pg_constraint foreign_key
    JOIN pg_catalog.pg_class dependent ON dependent.oid = foreign_key.conrelid
    JOIN pg_catalog.pg_namespace dependent_schema ON dependent_schema.oid = dependent.relnamespace
    WHERE foreign_key.contype = 'f'
      AND foreign_key.confrelid = @oid
      AND foreign_key.conrelid <> @oid
    ORDER BY name
    """;

    private static async Task<IReadOnlyList<string>> ReadDependentObjectsAsync(
        NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DependentObjectsSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("familyMarker", GeometryFamilyViews.MarkerPrefix + "%");
        command.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, table.Oid);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<IReadOnlyList<ImportedTableReference>> ReadReferenceRowsAsync(
        NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var references = new List<ImportedTableReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add(new ImportedTableReference(reader.GetInt32(0), reader.GetString(1)));
        }

        return references;
    }

    private static async Task<bool> RelationExistsAsync(
        NpgsqlTransaction transaction, string qualifiedName, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@relation) IS NOT NULL", transaction.Connection, transaction);
        command.Parameters.AddWithValue("relation", qualifiedName);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    // The table is named by its relation id, so the statement carries the catalog's own quoted name. RESTRICT refuses
    // a table any other database object still depends on.
    private static async Task<bool> TryDropTableAsync(
        NpgsqlTransaction transaction, ImportedTable table, CancellationToken cancellationToken)
    {
        string catalogName;
        await using (var name = new NpgsqlCommand("SELECT @oid::regclass::text", transaction.Connection, transaction))
        {
            name.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, table.Oid);
            catalogName = (string)(await name.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        try
        {
            await using var drop = new NpgsqlCommand("DROP TABLE " + catalogName + " RESTRICT", transaction.Connection, transaction);
            await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
        {
            return false;
        }
    }

    private static void AddTable(NpgsqlCommand command, ImportedTable table)
    {
        command.Parameters.AddWithValue("schema", table.Schema);
        command.Parameters.AddWithValue("table", table.Table);
        command.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, table.Oid);
    }
}
