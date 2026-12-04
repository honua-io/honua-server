// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// A replace import rebuilds the table from the new file alone. Layers already published from that
// table keep serving their declared fields, so every one of them must still exist with a compatible
// type; otherwise the replacement is refused before the swap and the live table stays as it was.
internal static class ReplaceImportPublishedFieldGuard
{
    internal sealed record ReplacementTables
    {
        public required string MetadataSchema { get; init; }

        public required string Schema { get; init; }

        public required string Table { get; init; }

        public required string StagingTable { get; init; }
    }

    private sealed record PublishedField
    {
        public required string LayerName { get; init; }

        public required string FieldName { get; init; }

        public required string FieldType { get; init; }

        public string? StagingType { get; init; }
    }

    public static async Task ThrowIfPublishedFieldsBreakAsync(
        NpgsqlTransaction transaction,
        ReplacementTables tables,
        CancellationToken cancellationToken)
    {
        var broken = (await ReadPublishedFieldsAsync(transaction, tables, cancellationToken).ConfigureAwait(false))
            .Where(field => field.StagingType is null || !SameValueFamily(field))
            .ToArray();
        if (broken.Length == 0)
        {
            return;
        }

        var problems = broken
            .GroupBy(field => field.LayerName, StringComparer.Ordinal)
            .Select(layer => $"layer '{layer.Key}': {string.Join(", ", layer.Select(Describe))}");
        throw new InvalidDataException(
            "The replacement file would break published layers, so the existing table was kept. "
            + string.Join("; ", problems)
            + ". Include these columns with compatible values, or remove the fields from the layers first.");
    }

    private static string Describe(PublishedField field)
        => field.StagingType is null
            ? $"field '{field.FieldName}' is missing"
            : $"field '{field.FieldName}' changes from {field.FieldType} to {PublishFieldTypePolicy.MapPostgresType(field.StagingType)}";

    private static async Task<List<PublishedField>> ReadPublishedFieldsAsync(
        NpgsqlTransaction transaction,
        ReplacementTables tables,
        CancellationToken cancellationToken)
    {
        var layers = SchemaSearchPath.QualifyTable("layers", tables.MetadataSchema);
        var layerFields = SchemaSearchPath.QualifyTable("layer_fields", tables.MetadataSchema);
        var sql = $"""
            SELECT layer.layer_name, field.field_name, field.field_type, staged.data_type
            FROM {layers} layer
            INNER JOIN {layerFields} field ON field.layer_id = layer.layer_id
            LEFT JOIN information_schema.columns staged
                ON staged.table_schema = @schema
               AND staged.table_name = @stagingTable
               AND staged.column_name = field.field_name
            WHERE layer.table_schema = @schema
              AND layer.table_name = @table
              AND field.field_type NOT IN ('Geometry', 'Geography')
            ORDER BY layer.layer_name, field.field_order;
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", tables.Schema);
        command.Parameters.AddWithValue("@table", tables.Table);
        command.Parameters.AddWithValue("@stagingTable", tables.StagingTable);
        var fields = new List<PublishedField>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            fields.Add(new PublishedField
            {
                LayerName = reader.GetString(0),
                FieldName = reader.GetString(1),
                FieldType = reader.GetString(2),
                StagingType = reader.IsDBNull(3) ? null : reader.GetString(3)
            });
        }

        return fields;
    }

    private static bool SameValueFamily(PublishedField field)
        => Enum.TryParse<MetadataV2FieldType>(field.FieldType, ignoreCase: true, out var published)
           && ValueFamily(published) == ValueFamily(PublishFieldTypePolicy.MapPostgresType(field.StagingType!));

    private static MetadataV2FieldType ValueFamily(MetadataV2FieldType type) => type switch
    {
        MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => MetadataV2FieldType.BigInteger,
        MetadataV2FieldType.Float or MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => MetadataV2FieldType.Double,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => MetadataV2FieldType.DateTime,
        _ => type
    };
}
