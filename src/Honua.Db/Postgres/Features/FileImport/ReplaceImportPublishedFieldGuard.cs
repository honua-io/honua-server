// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// A replace import rebuilds the table from the new file alone. Layers already published from that
// table, directly or through its geometry-family views, keep serving their declared fields, so every one
// of them must still exist with a compatible type; ImportPublishedGeometryGuard refuses the replacement
// before the swap otherwise. ReplaceImportFieldDrift first moves staged columns to the published types they fit.
internal static class ReplaceImportPublishedFieldGuard
{
    private sealed record PublishedField
    {
        public required string LayerName { get; init; }

        public required string FieldName { get; init; }

        public required string FieldType { get; init; }

        public string? StagingType { get; init; }
    }

    public static async Task<IEnumerable<string>> DescribeBrokenFieldsAsync(
        NpgsqlTransaction transaction,
        ImportPublishedGeometryGuard.StagedGeometry staged,
        CancellationToken cancellationToken)
        => (await ReadPublishedFieldsAsync(transaction, staged, cancellationToken).ConfigureAwait(false))
            .Where(field => field.StagingType is null || !StillFits(field))
            .GroupBy(field => field.LayerName, StringComparer.Ordinal)
            .Select(layer => $"layer '{layer.Key}': {string.Join(", ", layer.Select(Describe))}");

    private static string Describe(PublishedField field)
        => field.StagingType is null
            ? $"field '{field.FieldName}' is missing"
            : $"field '{field.FieldName}' changes from {field.FieldType} to {PublishFieldTypePolicy.MapPostgresType(field.StagingType)}";

    private static async Task<List<PublishedField>> ReadPublishedFieldsAsync(
        NpgsqlTransaction transaction,
        ImportPublishedGeometryGuard.StagedGeometry staged,
        CancellationToken cancellationToken)
    {
        var layers = SchemaSearchPath.QualifyTable("layers", staged.Live.MetadataSchema);
        var layerFields = SchemaSearchPath.QualifyTable("layer_fields", staged.Live.MetadataSchema);
        var sql = $"""
            SELECT layer.layer_name, field.field_name, field.field_type, staged.data_type
            FROM {layers} layer
            INNER JOIN {layerFields} field ON field.layer_id = layer.layer_id
            LEFT JOIN information_schema.columns staged
                ON staged.table_schema = @schema
               AND staged.table_name = @stagingTable
               AND staged.column_name = field.field_name
            WHERE layer.table_schema = @schema
              AND layer.table_name = ANY(@tables)
              AND COALESCE(layer.storage_options ->> 'managedStore', 'false') <> 'true'
              AND field.field_type NOT IN ('Geometry', 'Geography')
            ORDER BY layer.layer_name, field.field_order;
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", staged.Live.Schema);
        command.Parameters.AddWithValue("@tables", PublishedImportLayers.BoundTables(staged.Live.Name));
        command.Parameters.AddWithValue("@stagingTable", staged.StagingTable);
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

    private static bool StillFits(PublishedField field)
        => Enum.TryParse<MetadataV2FieldType>(field.FieldType, ignoreCase: true, out var published)
           && Accepts(published, PublishFieldTypePolicy.MapPostgresType(field.StagingType!));

    // A whole-number field accepts decimal numbers: the layer refresh widens it, as it does after an append.
    internal static bool Accepts(MetadataV2FieldType published, MetadataV2FieldType staged)
        => ValueFamily(published) == ValueFamily(staged)
           || (ValueFamily(published) == MetadataV2FieldType.BigInteger && ValueFamily(staged) == MetadataV2FieldType.Double);

    private static MetadataV2FieldType ValueFamily(MetadataV2FieldType type) => type switch
    {
        MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => MetadataV2FieldType.BigInteger,
        MetadataV2FieldType.Float or MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => MetadataV2FieldType.Double,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => MetadataV2FieldType.DateTime,
        _ => type
    };
}
