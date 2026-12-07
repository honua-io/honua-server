// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Low-level SQL/string helpers shared across the publishing partials.
//
// Includes service-name and identifier normalization, identifier/literal quoting, the
// canonical geometry expression builder used during materialization, the chunked
// jsonb_build_object expression used to project source attributes into features.attributes,
// the nullable-double parameter helper, and the column-lookup convenience. Lives in its own
// file because these primitives are referenced by Validation, TableIntrospection,
// LayerPersistence, and ExtentRefresh — keeping them adjacent to any one of those would
// imply a false ownership.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private static string NormalizeServiceName(string? serviceName)
    {
        return string.IsNullOrWhiteSpace(serviceName) ? DefaultServiceName : serviceName.Trim();
    }

    private static bool IsSafeIdentifier(string value) => SchemaSearchPath.IsValidIdentifier(value);

    private static string BuildCanonicalGeometryExpression(string sourceGeometry)
    {
        return $"""
            CASE
                WHEN {sourceGeometry} IS NULL THEN NULL
                WHEN ST_SRID({sourceGeometry}::geometry) = 0
                    THEN ST_SetSRID({sourceGeometry}::geometry, @srid)
                WHEN ST_SRID({sourceGeometry}::geometry) = @srid
                    THEN {sourceGeometry}::geometry
                ELSE ST_Transform({sourceGeometry}::geometry, @srid)
            END
            """;
    }

    private async Task<string> ResolveCanonicalFeaturesTableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var schema = await ResolveCanonicalFeaturesSchemaAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        return $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier("features")}";
    }

    // Publish and refresh connections carry the role's own search path, so resolve the
    // canonical managed features table strictly by its qualified schema name (trying the active
    // request/test schema first, then the configured server metadata schema for external DBs).
    private async Task<string> ResolveCanonicalFeaturesSchemaAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT namespace.nspname
            FROM pg_class AS relation
            JOIN pg_namespace AS namespace ON namespace.oid = relation.relnamespace
            WHERE relation.oid = coalesce(to_regclass(@requestTable), to_regclass(@configuredTable));
            """;

        var configuredSchema = PostgresSchemaConfiguration.ResolveFeatureStoreSchema(_configuredMetadataSchema);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("requestTable", NpgsqlDbType.Text)
        {
            Value = $"{SqlIdentifier.QuoteIdentifier(ConfiguredFeatureSchema)}.{SqlIdentifier.QuoteIdentifier("features")}"
        });
        command.Parameters.Add(new NpgsqlParameter("configuredTable", NpgsqlDbType.Text)
        {
            Value = $"{SqlIdentifier.QuoteIdentifier(configuredSchema)}.{SqlIdentifier.QuoteIdentifier("features")}"
        });
        var schema = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(schema))
        {
            throw new InvalidOperationException("The canonical features table is not available in the configured schema.");
        }

        return schema;
    }

    // A snapshot keys each value by the field name the layer publishes, read from its source column.
    private sealed record SnapshotAttribute(string FieldName, string SourceColumn);

    private static List<SnapshotAttribute> SnapshotAttributesFor(
        IEnumerable<ColumnInfo> columns, IReadOnlyList<LayerFieldInsert> fields)
        => columns.Select(column => new SnapshotAttribute(
                fields.FirstOrDefault(field => string.Equals(field.SourceColumn, column.Name, StringComparison.Ordinal))?.Name
                    ?? column.Name,
                column.Name))
            .ToList();

    private static string BuildAttributesExpression(IReadOnlyList<SnapshotAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return "'{}'::jsonb";
        }

        if (attributes.Count <= MaxJsonbBuildObjectPairs)
        {
            return BuildAttributesExpressionChunk(attributes);
        }

        var chunks = attributes
            .Chunk(MaxJsonbBuildObjectPairs)
            .Select(BuildAttributesExpressionChunk);
        return string.Join(" || ", chunks);
    }

    private static string BuildAttributesExpressionChunk(IReadOnlyList<SnapshotAttribute> attributes)
    {
        var parts = new List<string>(attributes.Count * 2);
        foreach (var attribute in attributes)
        {
            parts.Add(QuoteLiteral(attribute.FieldName));
            parts.Add($"src.{SqlIdentifier.QuoteIdentifier(attribute.SourceColumn)}");
        }

        return $"jsonb_build_object({string.Join(", ", parts)})";
    }

    private static string QuoteLiteral(string literal)
        => "'" + literal.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static void AddNullableDouble(NpgsqlCommand command, string name, double? value)
    {
        var parameter = command.Parameters.Add(name, NpgsqlDbType.Double);
        parameter.Value = (object?)value ?? DBNull.Value;
    }

    private static ColumnInfo? FindColumn(TableInfo tableInfo, string columnName)
        => tableInfo.Columns.FirstOrDefault(column =>
            column.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase));
}
