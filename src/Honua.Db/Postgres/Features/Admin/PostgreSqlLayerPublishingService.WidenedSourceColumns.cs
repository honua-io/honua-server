// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// An append can widen an imported column from whole numbers to decimal numbers. The layers published
// from that table then advertise the wider type, so clients do not round the new values.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record RetypedField(int LayerId, string FieldName, MetadataV2FieldType Type);

    private sealed record PublishedWholeNumberField
    {
        public required int LayerId { get; init; }

        public required string FieldName { get; init; }

        public required MetadataV2FieldType PublishedType { get; init; }

        public required (string Schema, string Table) SourceTable { get; init; }
    }

    private async Task FollowWidenedSourceColumnsAsync(SourceRefresh refresh, CancellationToken cancellationToken)
    {
        await using var databases = await OpenPublicationDatabasesAsync(refresh.ConnectionString, refresh.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await databases.Catalog.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var wholeNumberFields = await ReadWholeNumberFieldsAsync(transaction, refresh.SourceLayerIds, cancellationToken).ConfigureAwait(false);
        var widened = await ReadWidenedFieldsAsync(databases.Source, wholeNumberFields, cancellationToken).ConfigureAwait(false);
        if (widened.Count == 0)
        {
            return;
        }

        foreach (var field in widened)
        {
            await UpdateFieldTypeAsync(transaction, field, cancellationToken).ConfigureAwait(false);
        }

        var change = new LayerFieldsChange(
            refresh,
            widened.Select(static field => field.LayerId).ToHashSet(),
            (layerId, fields) => WithRetypedFields(fields, widened, layerId));
        await CommitLayerFieldsChangeAsync(transaction, change, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<PublishedWholeNumberField>> ReadWholeNumberFieldsAsync(
        NpgsqlTransaction transaction,
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT field.layer_id, field.field_name, field.field_type, layer.table_schema, layer.table_name
            FROM {LayerFieldsTable} field
            INNER JOIN {LayersTable} layer ON layer.layer_id = field.layer_id
            WHERE field.layer_id = ANY(@layerIds);
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerIds", layerIds.ToArray());
        var fields = new List<PublishedWholeNumberField>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (ParseWholeNumber(reader.GetString(2)) is { } publishedType)
            {
                fields.Add(new PublishedWholeNumberField
                {
                    LayerId = reader.GetInt32(0),
                    FieldName = reader.GetString(1),
                    PublishedType = publishedType,
                    SourceTable = (reader.GetString(3), reader.GetString(4)),
                });
            }
        }

        return fields;
    }

    // A whole-number field whose source column now stores doubles.
    private static async Task<List<RetypedField>> ReadWidenedFieldsAsync(
        NpgsqlConnection source,
        IReadOnlyList<PublishedWholeNumberField> fields,
        CancellationToken cancellationToken)
    {
        var widened = new List<RetypedField>();
        if (fields.Count == 0)
        {
            return widened;
        }

        const string sql = """
            SELECT field.ordinality::int, source.data_type::text
            FROM unnest(@schemas, @tables, @columns) WITH ORDINALITY AS field(table_schema, table_name, column_name, ordinality)
            INNER JOIN information_schema.columns source
                ON source.table_schema = field.table_schema
               AND source.table_name = field.table_name
               AND source.column_name = field.column_name;
            """;
        await using var command = new NpgsqlCommand(sql, source);
        command.Parameters.AddWithValue("@schemas", fields.Select(static field => field.SourceTable.Schema).ToArray());
        command.Parameters.AddWithValue("@tables", fields.Select(static field => field.SourceTable.Table).ToArray());
        command.Parameters.AddWithValue("@columns", fields.Select(static field => field.FieldName).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var field = fields[reader.GetInt32(0) - 1];
            var sourceDataType = reader.GetString(1);
            if (PublishFieldTypePolicy.WidensWholeNumber(field.PublishedType, sourceDataType))
            {
                widened.Add(new RetypedField(field.LayerId, field.FieldName, PublishFieldTypePolicy.MapPostgresType(sourceDataType)));
            }
        }

        return widened;
    }

    private static MetadataV2FieldType? ParseWholeNumber(string publishedType)
        => Enum.TryParse<MetadataV2FieldType>(publishedType, ignoreCase: true, out var type)
           && type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
            ? type
            : null;

    private static IReadOnlyList<MetadataV2Field> WithRetypedFields(
        IReadOnlyList<MetadataV2Field> fields, IReadOnlyList<RetypedField> retyped, int layerId)
        => [.. fields.Select(field => retyped.FirstOrDefault(candidate => candidate.LayerId == layerId
                && string.Equals(candidate.FieldName, field.Name, StringComparison.OrdinalIgnoreCase)) is { } match
            ? field with { Type = match.Type }
            : field)];

    private async Task UpdateFieldTypeAsync(NpgsqlTransaction transaction, RetypedField field, CancellationToken cancellationToken)
    {
        await using var update = new NpgsqlCommand(
            $"UPDATE {LayerFieldsTable} SET field_type = @type WHERE layer_id = @layerId AND field_name = @fieldName",
            transaction.Connection,
            transaction);
        update.Parameters.AddWithValue("@type", field.Type.ToString());
        update.Parameters.AddWithValue("@layerId", field.LayerId);
        update.Parameters.AddWithValue("@fieldName", field.FieldName);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
