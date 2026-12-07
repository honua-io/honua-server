// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// A replace types each column from the new file alone, so a column that is empty this time, or whose numbers
// happen to be whole, can come out with another type than the field its layers publish. Before the published
// field guard runs, such a staged column takes the published type when every stored value converts to it: an
// empty column, whole numbers under a decimal field, numbers under a text field. A whole-number field whose
// new values include decimals keeps the decimal column, and the layer refresh widens the field as an append
// does. Values that do not convert, such as text under a number field, leave the column for the guard to refuse.
internal static class ReplaceImportFieldDrift
{
    private sealed record DriftedField(string Name, string PublishedPostgresType, string StagedType);

    public static async Task FollowPublishedTypesAsync(
        NpgsqlTransaction transaction,
        ImportPublishedGeometryGuard.StagedGeometry staged,
        CancellationToken cancellationToken)
    {
        if (staged.ReplacementSrid is null)
        {
            return;
        }

        var catalog = (
            SchemaSearchPath.QualifyTable("layers", staged.Live.MetadataSchema),
            SchemaSearchPath.QualifyTable("layer_fields", staged.Live.MetadataSchema));
        if (!await CatalogExistsAsync(transaction, catalog, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        foreach (var field in await ReadDriftedFieldsAsync(transaction, staged, cancellationToken).ConfigureAwait(false))
        {
            if (await AllValuesConvertAsync(transaction, (staged, field), cancellationToken).ConfigureAwait(false))
            {
                await RetypeAsync(transaction, (staged, field), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> CatalogExistsAsync(
        NpgsqlTransaction transaction,
        (string Layers, string LayerFields) catalog,
        CancellationToken cancellationToken)
    {
        await using var exists = new NpgsqlCommand(
            "SELECT to_regclass(@layers) IS NOT NULL AND to_regclass(@layerFields) IS NOT NULL",
            transaction.Connection, transaction);
        exists.Parameters.AddWithValue("@layers", catalog.Layers);
        exists.Parameters.AddWithValue("@layerFields", catalog.LayerFields);
        return await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<List<DriftedField>> ReadDriftedFieldsAsync(
        NpgsqlTransaction transaction,
        ImportPublishedGeometryGuard.StagedGeometry staged,
        CancellationToken cancellationToken)
    {
        var layers = SchemaSearchPath.QualifyTable("layers", staged.Live.MetadataSchema);
        var layerFields = SchemaSearchPath.QualifyTable("layer_fields", staged.Live.MetadataSchema);
        await using var command = new NpgsqlCommand($"""
            SELECT field.field_name, min(field.field_type), min(column_info.data_type)
            FROM {layers} layer
            INNER JOIN {layerFields} field ON field.layer_id = layer.layer_id
            INNER JOIN information_schema.columns column_info
                ON column_info.table_schema = @schema
               AND column_info.table_name = @stagingTable
               AND column_info.column_name = field.field_name
            WHERE layer.table_schema = @schema
              AND layer.table_name = ANY(@tables)
              AND COALESCE(layer.storage_options ->> 'managedStore', 'false') <> 'true'
              AND field.field_type NOT IN ('Geometry', 'Geography')
            GROUP BY field.field_name
            HAVING count(DISTINCT lower(field.field_type)) = 1
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", staged.Live.Schema);
        command.Parameters.AddWithValue("@tables", PublishedImportLayers.BoundTables(staged.Live.Name));
        command.Parameters.AddWithValue("@stagingTable", staged.StagingTable);
        var drifted = new List<DriftedField>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Enum.TryParse<MetadataV2FieldType>(reader.GetString(1), ignoreCase: true, out var published)
                && PostgresTypeOf(published) is { } publishedType
                && reader.GetString(2) is var stagedType
                && !ReplaceImportPublishedFieldGuard.Accepts(published, PublishFieldTypePolicy.MapPostgresType(stagedType)))
            {
                drifted.Add(new DriftedField(reader.GetString(0), publishedType, stagedType));
            }
        }

        return drifted;
    }

    private static async Task<bool> AllValuesConvertAsync(
        NpgsqlTransaction transaction,
        (ImportPublishedGeometryGuard.StagedGeometry Staged, DriftedField Field) target,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT NOT EXISTS (
                SELECT 1 FROM {StagingRelation(target.Staged)}
                WHERE {SqlIdentifier.QuoteIdentifier(target.Field.Name)} IS NOT NULL
                  AND ({TypedValue(target.Field)} IS NULL{LosesDigits(target.Field)}))
            """, transaction.Connection, transaction) { CommandTimeout = 0 };
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task RetypeAsync(
        NpgsqlTransaction transaction,
        (ImportPublishedGeometryGuard.StagedGeometry Staged, DriftedField Field) target,
        CancellationToken cancellationToken)
    {
        var column = SqlIdentifier.QuoteIdentifier(target.Field.Name);
        await using var command = new NpgsqlCommand($"""
            ALTER TABLE {StagingRelation(target.Staged)} ALTER COLUMN {column} TYPE {target.Field.PublishedPostgresType}
            USING CASE WHEN {column} IS NULL THEN NULL ELSE {TypedValue(target.Field)} END
            """, transaction.Connection, transaction) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // A decimal (double) column rounds whole numbers past 2^53; such a value does not convert.
    private static string LosesDigits(DriftedField field)
        => field.PublishedPostgresType == "double precision"
            ? $" OR {TypedValue(field)}::numeric <> (properties ->> {NameLiteral(field)})::numeric"
            : string.Empty;

    private static string NameLiteral(DriftedField field) => $"'{field.Name.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string TypedValue(DriftedField field)
        => $"honua.{TypedValueFunction(field.PublishedPostgresType)}(properties, {NameLiteral(field)})";

    private static string TypedValueFunction(string postgresType) => postgresType switch
    {
        "bigint" => "import_typed_bigint",
        "double precision" => "import_typed_double",
        "boolean" => "import_typed_boolean",
        "date" => "import_typed_date",
        "timestamp with time zone" => "import_typed_timestamptz",
        _ => "import_typed_text",
    };

    private static string? PostgresTypeOf(MetadataV2FieldType published) => published switch
    {
        MetadataV2FieldType.String => "text",
        MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => "bigint",
        MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.Decimal => "double precision",
        MetadataV2FieldType.Boolean => "boolean",
        MetadataV2FieldType.Date => "date",
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => "timestamp with time zone",
        _ => null,
    };

    private static string StagingRelation(ImportPublishedGeometryGuard.StagedGeometry staged)
        => $"{SqlIdentifier.QuoteIdentifier(staged.Live.Schema)}.{SqlIdentifier.QuoteIdentifier(staged.StagingTable)}";
}
