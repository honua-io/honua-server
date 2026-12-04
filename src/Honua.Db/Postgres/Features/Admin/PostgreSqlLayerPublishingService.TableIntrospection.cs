// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Source-table introspection.
//
// All read-side discovery of the source PostgreSQL table — existence checks, estimated
// row count from pg_class, information_schema column enumeration, primary-key resolution,
// PostgreSQL-to-MetadataV2 type mapping, and the field-list builder used when materializing
// a published layer. Split out so the queries against information_schema / pg_class /
// pg_index live in one place and don't intermix with the publish-state mutations.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private async Task<TableInfo?> ResolveTableInfoAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }

        try
        {
            // Prefer the targeted single-table lookup: resolving one table through
            // full-catalog discovery costs ~4N+2 catalog queries on a database with
            // N spatial tables (row-count estimate + column introspection per table),
            // and PublishLayerAsync resolves twice (validation + publish).
            if (_tableDiscoveryService is PostgreSqlTableDiscoveryService postgresDiscovery)
            {
                return await postgresDiscovery
                    .DiscoverPostGisTableAsync(connectionString, schema, table, cancellationToken)
                    .ConfigureAwait(false);
            }

            var tables = await _tableDiscoveryService
                .DiscoverPostGisTablesAsync(connectionString, cancellationToken)
                .ConfigureAwait(false);

            return tables.FirstOrDefault(t =>
                string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.Table, table, StringComparison.OrdinalIgnoreCase));
        }
        // Intentionally broad: map any catalog/connection failure to the shared
        // LayerPublishingException so callers get a stable domain error instead of a raw
        // provider/connection-string exception.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.TableDiscoveryFailed(_logger, ex);
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Unknown,
                "Failed to discover tables for publishing.");
        }
    }

    private async Task<TableInfo?> ResolveTableInfoForValidationAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }

        var discovered = await ResolveTableInfoAsync(connectionString, schema, table, cancellationToken)
            .ConfigureAwait(false);
        if (discovered != null)
        {
            return discovered;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        return await _tableDiscoveryService.DiscoverNonSpatialTableAsync(
            connection, schema, table, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TableInfo?> ResolveTableInfoForValidationAsync(
        NpgsqlConnection connection, PostGisTableLookup lookup, CancellationToken cancellationToken)
    {
        var schema = lookup.Schema;
        var table = lookup.Table;
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }
        try
        {
            if (_tableDiscoveryService is PostgreSqlTableDiscoveryService postgresDiscovery)
            {
                return await postgresDiscovery.DiscoverPostGisTableAsync(
                    connection, lookup, cancellationToken).ConfigureAwait(false)
                    ?? await postgresDiscovery.DiscoverNonSpatialTableAsync(
                        connection, schema, table, lookup.Transaction, cancellationToken).ConfigureAwait(false);
            }
            var tables = await _tableDiscoveryService.DiscoverPostGisTablesAsync(connection, cancellationToken).ConfigureAwait(false);
            return tables.FirstOrDefault(candidate => candidate.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase) &&
                candidate.Table.Equals(table, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(lookup.GeometryColumn) ||
                 string.Equals(candidate.GeometryColumn, lookup.GeometryColumn.Trim(), StringComparison.OrdinalIgnoreCase)))
                ?? await _tableDiscoveryService.DiscoverNonSpatialTableAsync(connection, schema, table, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Log.TableDiscoveryFailed(_logger, ex);
            throw new LayerPublishingException(LayerPublishingErrorKind.Unknown, "Failed to discover tables for publishing.");
        }
    }

    private async Task<bool> TableExistsAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return false;
        }

        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema
                  AND table_name = @table
                  AND table_type IN ('BASE TABLE', 'FOREIGN TABLE')
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && exists;
    }

    private async Task<long?> GetEstimatedRowCountAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }

        const string sql = """
            SELECT reltuples::bigint
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result == null || result == DBNull.Value
            ? null
            : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task<List<ColumnInfo>> GetTableColumnsAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return [];
        }

        const string sql = """
            SELECT
                c.column_name,
                c.data_type,
                c.is_nullable,
                c.character_maximum_length,
                CASE WHEN pk.column_name IS NOT NULL THEN true ELSE false END as is_primary_key,
                (c.column_name IN ('properties', 'created_at') AND
                 col_description(to_regclass(format('%I.%I', c.table_schema, c.table_name)), c.ordinal_position)
                    = 'honua:import-bookkeeping:v1') IS TRUE AS is_internal_import_column
            FROM information_schema.columns c
            LEFT JOIN (
                SELECT a.attname as column_name
                FROM pg_index i
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
                JOIN pg_class cl ON cl.oid = i.indrelid
                JOIN pg_namespace n ON n.oid = cl.relnamespace
                WHERE i.indisprimary
                  AND n.nspname = @schema
                  AND cl.relname = @table
            ) pk ON pk.column_name = c.column_name
            WHERE c.table_schema = @schema
              AND c.table_name = @table
              AND c.data_type NOT IN ('geometry', 'geography')
              AND c.udt_name NOT IN ('geometry', 'geography')
            ORDER BY c.ordinal_position;
            """;

        var columns = new List<ColumnInfo>();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(new ColumnInfo
            {
                Name = reader.GetString(0),
                DataType = reader.GetString(1),
                IsNullable = reader.GetString(2) == "YES",
                MaxLength = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                IsPrimaryKey = reader.GetBoolean(4),
                IsInternalImportColumn = reader.GetBoolean(5)
            });
        }

        return columns;
    }

    private static List<ColumnInfo> ResolveSelectedColumns(
        List<ColumnInfo> columns,
        IReadOnlyList<string> selected)
    {
        if (selected == null || selected.Count == 0)
        {
            return columns.Where(column => !column.IsInternalImportColumn).ToList();
        }

        var lookup = columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var result = new List<ColumnInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in selected)
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            if (!lookup.TryGetValue(field, out var column))
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"Field '{field}' was not found on the source table.");
            }

            if (seen.Add(column.Name))
            {
                result.Add(column);
            }
        }

        return result;
    }

    private static string? ResolvePrimaryKeyName(
        List<ColumnInfo> selectedColumns,
        string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return requested.Trim();
        }

        var primaryKey = selectedColumns.FirstOrDefault(c => c.IsPrimaryKey)?.Name;
        if (!string.IsNullOrWhiteSpace(primaryKey))
        {
            return primaryKey;
        }

        return selectedColumns.FirstOrDefault(c => IsDefaultPrimaryKeyName(c.Name))?.Name;
    }

    private static bool IsDefaultPrimaryKeyName(string name)
    {
        return name.Equals("id", StringComparison.OrdinalIgnoreCase)
               || name.Equals("objectid", StringComparison.OrdinalIgnoreCase)
               || name.Equals("fid", StringComparison.OrdinalIgnoreCase);
    }

    private static List<LayerFieldInsert> BuildLayerFields(
        List<ColumnInfo> selectedColumns,
        ColumnInfo primaryKeyColumn,
        string? geometryColumn,
        IReadOnlyDictionary<string, MetadataV2FieldDomain> fieldDomains)
    {
        var fields = new List<LayerFieldInsert>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The object-id column is identity, never a domain-bearing attribute, so it
        // intentionally publishes without a domain even if the source advertised one.
        var primaryKeyType = MapPostgresType(primaryKeyColumn.DataType);
        fields.Add(new LayerFieldInsert(
            primaryKeyColumn.Name,
            primaryKeyType,
            primaryKeyColumn.MaxLength,
            primaryKeyColumn.IsNullable,
            null));
        _ = added.Add(primaryKeyColumn.Name);

        foreach (var column in selectedColumns)
        {
            if (added.Contains(column.Name))
            {
                continue;
            }

            var fieldType = MapPostgresType(column.DataType);
            fields.Add(new LayerFieldInsert(
                column.Name,
                fieldType,
                column.MaxLength,
                column.IsNullable,
                null,
                Domain: fieldDomains.TryGetValue(column.Name, out var domain) ? domain : null));
            _ = added.Add(column.Name);
        }

        if (!string.IsNullOrWhiteSpace(geometryColumn) && !added.Contains(geometryColumn))
        {
            fields.Add(new LayerFieldInsert(
                geometryColumn,
                MetadataV2FieldType.Geometry,
                null,
                true,
                "Geometry"));
        }

        return fields;
    }

    private static MetadataV2FieldType MapPostgresType(string dataType)
        => PublishFieldTypePolicy.MapPostgresType(dataType);

    // Source columns keep their physical names. A field whose column name no protocol can express
    // (a space, hyphen, dot or leading digit) publishes under a unique identifier, and a field named
    // like one the publication reserves publishes as source_<name> and is reported. Either way the
    // field records the column it reads.
    private static PublishedFieldNames WithPublishableFieldNames(
        List<LayerFieldInsert> fields, string primaryKeyColumn, IReadOnlyCollection<string> reservedNames)
    {
        var taken = fields.Select(static field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var named = fields.Select(field =>
        {
            if (field.Type is MetadataV2FieldType.Geometry
                || field.Name.Equals(primaryKeyColumn, StringComparison.OrdinalIgnoreCase))
            {
                return field;
            }

            if (reservedNames.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
            {
                var published = ClaimFieldName(ReservedNameAliasPrefix + field.Name, taken);
                warnings.Add(ReservedNameWarning(field.Name, published));
                return field with { Name = published, SourceColumn = field.Name };
            }

            return SqlIdentifier.IsUnicodeIdentifier(field.Name)
                ? field
                : field with { Name = ClaimFieldName(SqlIdentifier.ToUnicodeIdentifier(field.Name), taken), SourceColumn = field.Name };
        }).ToList();
        return new PublishedFieldNames(named, warnings);
    }

    private static string ClaimFieldName(string candidate, HashSet<string> taken)
    {
        var name = FitIdentifierBytes(candidate, string.Empty);
        for (var suffix = 2; !taken.Add(name); suffix++)
        {
            name = FitIdentifierBytes(candidate, "_" + suffix.ToString(CultureInfo.InvariantCulture));
        }

        return name;
    }

    // A published name is also a result-column alias, so it keeps PostgreSQL's 63-byte limit.
    private static string FitIdentifierBytes(string candidate, string suffix)
    {
        const int maxIdentifierBytes = 63;
        var budget = maxIdentifierBytes - Encoding.UTF8.GetByteCount(suffix);
        var builder = new StringBuilder(candidate.Length + suffix.Length);
        foreach (var rune in candidate.EnumerateRunes())
        {
            budget -= rune.Utf8SequenceLength;
            if (budget < 0)
            {
                break;
            }

            builder.Append(rune);
        }

        return builder.Append(suffix).ToString();
    }

    private static string[] SmallintFieldNames(List<ColumnInfo> columns, List<LayerFieldInsert> fields)
    {
        var smallintColumns = columns
            .Where(static column => column.DataType.Equals("smallint", StringComparison.OrdinalIgnoreCase))
            .Select(static column => column.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fields
            .Where(field => smallintColumns.Contains(field.SourceColumn ?? field.Name))
            .Select(static field => field.Name)
            .ToArray();
    }

    private static List<LayerFieldInsert> WithExactFieldTypes(
        List<LayerFieldInsert> fields, List<ColumnInfo> columns, PublishFieldTypePolicy typePolicy)
    {
        var columnTypes = columns
            .GroupBy(static column => column.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First().DataType, StringComparer.OrdinalIgnoreCase);
        return fields.Select(field => columnTypes.TryGetValue(field.Name, out var dataType)
                && typePolicy.Map(field.Name, dataType) is var exact and (MetadataV2FieldType.Decimal or MetadataV2FieldType.TimestampOffset)
                ? field with { Type = exact }
                : field)
            .ToList();
    }

    private async Task<bool> HonuaTableExistsAsync(
        NpgsqlConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @metadataSchema
                  AND table_name = @tableName
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@metadataSchema", MetadataSchemaName);
        command.Parameters.AddWithValue("@tableName", tableName);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && exists;
    }
}
