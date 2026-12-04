// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A column that an append adds to a published table is a compatible change, so the layers published
// from the table gain it as a field. Only columns the append marked are added: columns left out when a
// layer was published stay out. The marks are cleared once the layers have the fields.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record AddedField(int LayerId, string FieldName, MetadataV2FieldType Type);

    private sealed record MarkedColumn(string Schema, string Table, string Column);

    private sealed record MarkedColumns(List<AddedField> Unpublished, List<MarkedColumn> Marks);

    // Returns true when layers gained fields, so their refresh metadata must be read again.
    private async Task<bool> FollowSourceColumnChangesAsync(
        string connectionString,
        IReadOnlyList<MaterializeRefreshMetadata> layers,
        CancellationToken cancellationToken)
    {
        await FollowWidenedSourceColumnsAsync(connectionString, layers, cancellationToken).ConfigureAwait(false);
        return await FollowAddedSourceColumnsAsync(connectionString, layers, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> FollowAddedSourceColumnsAsync(
        string connectionString,
        IReadOnlyList<MaterializeRefreshMetadata> layers,
        CancellationToken cancellationToken)
    {
        int[] layerIds = [.. layers.Where(static layer => !layer.IsManagedStore).Select(static layer => layer.LayerId)];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var marked = await ReadMarkedColumnsAsync(transaction, layerIds, cancellationToken).ConfigureAwait(false);
        foreach (var field in marked.Unpublished)
        {
            await InsertAddedFieldAsync(transaction, field, cancellationToken).ConfigureAwait(false);
        }

        await ClearMarksAsync(transaction, marked.Marks, cancellationToken).ConfigureAwait(false);
        var added = marked.Unpublished;
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = added.Count == 0 ? null : await RetryMetadataGraphConflictAsync(() => SyncLayerFieldsIntoV2GraphAsync(
                new LayerFieldsChange(added.Select(static field => field.LayerId).ToHashSet(), (layerId, fields) => WithAddedFields(fields, added, layerId)),
                sharedMetadataTransaction,
                cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return added.Count > 0 || marked.Marks.Count > 0;
    }

    // Only the marks read here are cleared, so a column an append marks while this runs waits for the next refresh.
    private async Task<MarkedColumns> ReadMarkedColumnsAsync(
        NpgsqlTransaction transaction,
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT layer.layer_id, layer.table_schema, layer.table_name, source.column_name::text, source.data_type::text,
                   EXISTS (
                       SELECT 1 FROM {LayerFieldsTable} field
                       WHERE field.layer_id = layer.layer_id AND lower(field.field_name) = lower(source.column_name))
            FROM {LayersTable} layer
            INNER JOIN information_schema.columns source
                ON source.table_schema = layer.table_schema
               AND source.table_name = layer.table_name
            WHERE layer.layer_id = ANY(@layerIds)
              AND col_description(format('%I.%I', layer.table_schema, layer.table_name)::regclass, source.ordinal_position::int) = @marker
            ORDER BY layer.layer_id, source.ordinal_position;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerIds", layerIds.ToArray());
        command.Parameters.AddWithValue("@marker", ImportAddedColumns.Marker);
        var marked = new MarkedColumns([], []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            marked.Marks.Add(new MarkedColumn(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            if (!reader.GetBoolean(5))
            {
                marked.Unpublished.Add(new AddedField(reader.GetInt32(0), reader.GetString(3), PublishFieldTypePolicy.MapPostgresType(reader.GetString(4))));
            }
        }

        return marked;
    }

    private async Task InsertAddedFieldAsync(NpgsqlTransaction transaction, AddedField field, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {LayerFieldsTable} (layer_id, field_name, field_type, field_order, nullable)
            SELECT @layerId, @fieldName, @fieldType, COALESCE(max(field_order), 0) + 1, true
            FROM {LayerFieldsTable}
            WHERE layer_id = @layerId
            HAVING bool_or(lower(field_name) = lower(@fieldName)) IS NOT TRUE;
            """, transaction.Connection, transaction);
        insert.Parameters.AddWithValue("@layerId", field.LayerId);
        insert.Parameters.AddWithValue("@fieldName", field.FieldName);
        insert.Parameters.AddWithValue("@fieldType", field.Type.ToString());
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ClearMarksAsync(
        NpgsqlTransaction transaction,
        IEnumerable<MarkedColumn> marks,
        CancellationToken cancellationToken)
    {
        foreach (var mark in marks.Distinct())
        {
            await using var clear = new NpgsqlCommand(
                $"COMMENT ON COLUMN {SqlIdentifier.QuoteIdentifier(mark.Schema)}.{SqlIdentifier.QuoteIdentifier(mark.Table)}.{SqlIdentifier.QuoteIdentifier(mark.Column)} IS NULL",
                transaction.Connection,
                transaction);
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<MetadataV2Field> WithAddedFields(
        IReadOnlyList<MetadataV2Field> fields, IReadOnlyList<AddedField> added, int layerId)
        => [.. fields, .. added
            .Where(field => field.LayerId == layerId
                && !fields.Any(existing => string.Equals(existing.Name, field.FieldName, StringComparison.OrdinalIgnoreCase)))
            .Select(static field => MapLayerFieldToMetadataV2(
                new LayerFieldInsert(field.FieldName, field.Type, MaxLength: null, Nullable: true, Description: null),
                primaryKeyColumn: string.Empty,
                geometryColumn: null))];
}
