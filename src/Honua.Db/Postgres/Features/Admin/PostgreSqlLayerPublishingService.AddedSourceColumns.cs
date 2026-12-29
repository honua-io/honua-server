// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A column that an append or a replacement adds to a published table is a compatible change, so the layers
// published from the table gain it as a field. Only columns the import marked are added: columns left out when a
// layer was published, or added to the table outside an import, stay out until a refresh names them.
// The marks are cleared once the layers have the fields; a column keeps the comment that followed its mark.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record AddedField(int LayerId, string FieldName, MetadataV2FieldType Type)
    {
        public string? SourceTitle { get; init; }
    }

    private sealed record MarkedColumn(string Schema, string Table, string Column)
    {
        public string? KeptComment { get; init; }
    }

    private sealed record MarkedColumns(List<AddedField> Unpublished, List<MarkedColumn> Marks);

    private sealed record AddedFields(SourceRefresh Refresh, IReadOnlyList<AddedField> Fields);

    // Returns true when layers gained fields, so their refresh metadata must be read again.
    private async Task<bool> FollowSourceColumnChangesAsync(SourceRefresh refresh, CancellationToken cancellationToken)
    {
        await FollowWidenedSourceColumnsAsync(refresh, cancellationToken).ConfigureAwait(false);
        return await FollowAddedSourceColumnsAsync(refresh, cancellationToken).ConfigureAwait(false);
    }

    // Only an import marks columns, and imports write tables in the server's own database.
    private async Task<bool> FollowAddedSourceColumnsAsync(SourceRefresh refresh, CancellationToken cancellationToken)
    {
        await using var databases = await OpenPublicationDatabasesAsync(refresh.ConnectionString, refresh.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        if (!databases.SourceIsCatalog)
        {
            return false;
        }

        await using var transaction = await databases.Catalog.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var marked = await ReadMarkedColumnsAsync(transaction, refresh.SourceLayerIds, cancellationToken).ConfigureAwait(false);
        await ClearMarksAsync(transaction, marked.Marks, cancellationToken).ConfigureAwait(false);
        await CommitAddedFieldsAsync(transaction, new AddedFields(refresh, marked.Unpublished), cancellationToken).ConfigureAwait(false);
        return marked.Unpublished.Count > 0 || marked.Marks.Count > 0;
    }

    // The named columns are checked against the source table before any is published, so a refused request changes
    // nothing. A column already published is skipped, so retrying a sync that failed after publishing it succeeds.
    private async Task PublishRequestedSourceColumnsAsync(
        SourceRefresh refresh, IReadOnlyList<string> columnsToPublish, CancellationToken cancellationToken)
    {
        if (columnsToPublish.Count == 0)
        {
            return;
        }

        var layer = refresh.Layers[0];
        var table = await RequireSourceTableAsync(refresh, cancellationToken).ConfigureAwait(false);
        var sourceColumns = await ReadSourceColumnsAsync(refresh.Source, cancellationToken).ConfigureAwait(false);
        var selection = SelectRequestedSourceColumns(
            new RequestedSourceColumns(table, columnsToPublish)
            {
                PublishedSourceColumns = new HashSet<string>(
                    layer.FieldNames.Select(name => sourceColumns.GetValueOrDefault(name) ?? name), StringComparer.OrdinalIgnoreCase),
                PublicFieldNames = new HashSet<string>(layer.FieldNames, StringComparer.OrdinalIgnoreCase),
                GeometryColumn = layer.GeometryColumn,
            });
        if (selection.Refused.Count > 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Layer '{layer.LayerName}' cannot add {string.Join(", ", selection.Refused.Select(static name => $"'{name}'"))}: "
                    + "only columns of its source table that it does not publish yet, and whose name no published field already uses, "
                    + "can be added.",
                layer.LayerId);
        }

        await using var databases = await OpenPublicationDatabasesAsync(refresh.ConnectionString, refresh.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await databases.Catalog.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var added = selection.Columns
            .Select(column => new AddedField(layer.LayerId, column.Name, PublishFieldTypePolicy.MapPostgresType(column.DataType))
            {
                SourceTitle = column.SourceName,
            })
            .ToList();
        await CommitAddedFieldsAsync(transaction, new AddedFields(refresh, added), cancellationToken).ConfigureAwait(false);
    }

    private sealed record RequestedSourceColumns(TableInfo Table, IReadOnlyList<string> Names)
    {
        public required HashSet<string> PublishedSourceColumns { get; init; }

        public required HashSet<string> PublicFieldNames { get; init; }

        public required string? GeometryColumn { get; init; }
    }

    private sealed record SourceColumnSelection(IReadOnlyList<ColumnInfo> Columns, IReadOnlyList<string> Refused);

    private static SourceColumnSelection SelectRequestedSourceColumns(RequestedSourceColumns request)
    {
        var unpublished = FindUnpublishedSourceColumns(request.Table, request.PublishedSourceColumns, request.GeometryColumn);
        var columns = new List<ColumnInfo>();
        var refused = new List<string>();
        var fieldNames = new HashSet<string>(request.PublicFieldNames, StringComparer.OrdinalIgnoreCase);
        foreach (var name in request.Names.Distinct(StringComparer.Ordinal))
        {
            var inTable = request.Table.Columns.Any(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase));
            if (inTable && request.PublishedSourceColumns.TryGetValue(name, out var published))
            {
                if (published != name && HasColumn(request.Table, name) && HasColumn(request.Table, published))
                {
                    refused.Add(name);
                }

                continue;
            }

            var column = unpublished.FirstOrDefault(candidate => candidate.Name == name)
                ?? unpublished.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            if (column is not null && columns.Contains(column))
            {
                continue;
            }

            if (column is null || !fieldNames.Add(name))
            {
                refused.Add(name);
            }
            else
            {
                columns.Add(column);
            }
        }

        return new SourceColumnSelection(columns, refused);
    }

    private static bool HasColumn(TableInfo table, string name)
        => table.Columns.Any(column => column.Name == name);

    // The geometry column and the columns an import keeps for itself are never offered as fields.
    internal static IReadOnlyList<ColumnInfo> FindUnpublishedSourceColumns(
        TableInfo table, IReadOnlyCollection<string> publishedSourceColumns, string? geometryColumn)
    {
        var published = new HashSet<string>(publishedSourceColumns, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(geometryColumn))
        {
            published.Add(geometryColumn);
        }

        return [.. table.Columns.Where(column => !column.IsInternalImportColumn
            && !published.Contains(column.Name)
            && !string.Equals(column.Name, table.GeometryColumn, StringComparison.OrdinalIgnoreCase))];
    }

    private async Task CommitAddedFieldsAsync(NpgsqlTransaction transaction, AddedFields added, CancellationToken cancellationToken)
    {
        var layerIds = added.Fields.Select(static field => field.LayerId).ToHashSet();
        var settings = await ReadFieldSettingsAsync(transaction, layerIds, cancellationToken).ConfigureAwait(false);
        foreach (var field in added.Fields)
        {
            await InsertAddedFieldAsync(transaction, field, cancellationToken).ConfigureAwait(false);
        }

        var change = added.Fields.Count == 0 ? null : new LayerFieldsChange(
            added.Refresh,
            layerIds,
            (layerId, fields) => WithAddedFields(fields, added.Fields, layerId))
        {
            Settings = settings,
        };
        await CommitLayerFieldsChangeAsync(transaction, change, cancellationToken).ConfigureAwait(false);
    }

    // Only the marks read here are cleared, so a column an import marks while this runs waits for the next refresh.
    // The sixth value also counts a geometry column as published, because it is never offered as a field.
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
                       OR source.udt_name IN ('geometry', 'geography'),
                   nullif(substr(marked.comment, length(@marker || @markSeparator) + 1), '')
            FROM {LayersTable} layer
            INNER JOIN information_schema.columns source
                ON source.table_schema = layer.table_schema
               AND source.table_name = layer.table_name
            CROSS JOIN LATERAL (SELECT col_description(
                format('%I.%I', layer.table_schema, layer.table_name)::regclass, source.ordinal_position::int) AS comment) marked
            WHERE layer.layer_id = ANY(@layerIds)
              AND (marked.comment = @marker OR starts_with(marked.comment, @marker || @markSeparator))
            ORDER BY layer.layer_id, source.ordinal_position;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerIds", layerIds.ToArray());
        command.Parameters.AddWithValue("@marker", ImportAddedColumns.Marker);
        command.Parameters.AddWithValue("@markSeparator", ImportAddedColumns.MarkSeparator);
        var marked = new MarkedColumns([], []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            AddMarkedColumn(marked, reader);
        }

        return marked;
    }

    private static void AddMarkedColumn(MarkedColumns marked, NpgsqlDataReader row)
    {
        var keptComment = row.IsDBNull(6) ? null : row.GetString(6);
        marked.Marks.Add(new MarkedColumn(row.GetString(1), row.GetString(2), row.GetString(3)) { KeptComment = keptComment });
        if (!row.GetBoolean(5))
        {
            marked.Unpublished.Add(new AddedField(row.GetInt32(0), row.GetString(3), PublishFieldTypePolicy.MapPostgresType(row.GetString(4)))
            {
                SourceTitle = SourceTitleIn(keptComment),
            });
        }
    }

    private static string? SourceTitleIn(string? comment)
        => comment is not null && comment.StartsWith(ImportSourceNames.CommentPrefix, StringComparison.Ordinal)
            ? comment[ImportSourceNames.CommentPrefix.Length..]
            : null;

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
                "SELECT format('COMMENT ON COLUMN %I.%I.%I IS %L', @schema, @table, @column, @keptComment)",
                transaction.Connection,
                transaction);
            clear.Parameters.AddWithValue("@schema", mark.Schema);
            clear.Parameters.AddWithValue("@table", mark.Table);
            clear.Parameters.AddWithValue("@column", mark.Column);
            clear.Parameters.Add(new NpgsqlParameter<string?>("@keptComment", mark.KeptComment));
            var statement = (string)(await clear.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            await using var restore = new NpgsqlCommand(statement, transaction.Connection, transaction);
            await restore.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<MetadataV2Field> WithAddedFields(
        IReadOnlyList<MetadataV2Field> fields, IReadOnlyList<AddedField> added, int layerId)
        => [.. fields, .. added
            .Where(field => field.LayerId == layerId
                && !fields.Any(existing => string.Equals(existing.Name, field.FieldName, StringComparison.OrdinalIgnoreCase)))
            .Select(static field => MapLayerFieldToMetadataV2(
                new LayerFieldInsert(field.FieldName, field.Type, MaxLength: null, Nullable: true, Description: null)
                {
                    SourceTitle = field.SourceTitle,
                },
                primaryKeyColumn: string.Empty,
                geometryColumn: null))];
}
