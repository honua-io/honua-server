// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Source-table introspection.
//
// All read-side discovery of the source PostgreSQL table — existence checks, estimated
// row count from pg_class, catalog column enumeration, primary-key resolution,
// PostgreSQL-to-MetadataV2 type mapping, and the field-list builder used when materializing
// a published layer. Split out so the catalog queries live in one place and don't intermix
// with the publish-state mutations.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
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
        await RefuseServerFeatureTableAsync(connection, lookup, cancellationToken).ConfigureAwait(false);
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

    private async Task RefuseServerFeatureTableAsync(
        NpgsqlConnection connection, PostGisTableLookup lookup, CancellationToken cancellationToken)
    {
        if (_serverFeatureTable is not null
            && await _serverFeatureTable.IsServerTableAsync(
                connection, new DatabaseTableName(lookup.Schema, lookup.Table), cancellationToken).ConfigureAwait(false))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"'{lookup.Schema}.{lookup.Table}' is a server-owned table and cannot be published as a source.");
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
                FROM pg_catalog.pg_class AS c
                JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema
                  AND c.relname = @table
                  AND c.relkind IN ('r', 'p', 'f', 'v', 'm')
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && exists;
    }

    private sealed record SourceStorageLookup(string Schema, string Table)
    {
        public required NpgsqlConnection Connection { get; init; }
        public NpgsqlTransaction? Transaction { get; init; }
    }

    private static async Task<MetadataV2StorageType> GetSourceStorageTypeAsync(
        SourceStorageLookup lookup,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.relkind::text
            FROM pg_catalog.pg_class AS c
            JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema
              AND c.relname = @table
            LIMIT 1;
            """;

        await using var command = new NpgsqlCommand(sql, lookup.Connection, lookup.Transaction);
        command.Parameters.AddWithValue("@schema", lookup.Schema);
        command.Parameters.AddWithValue("@table", lookup.Table);
        var relkind = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return relkind is "v" or "m"
            ? MetadataV2StorageType.SqlView
            : MetadataV2StorageType.RelationalTable;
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

    internal static List<ColumnInfo> ResolveSelectedColumns(
        List<ColumnInfo> columns,
        IReadOnlyList<string> selected)
    {
        if (selected == null || selected.Count == 0)
        {
            return columns.Where(column => !column.IsInternalImportColumn).ToList();
        }

        var result = new List<ColumnInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var (exactLookup, caseInsensitiveLookup) = BuildColumnLookups(columns);

        foreach (var field in selected.Where(static value => !string.IsNullOrWhiteSpace(value)))
        {
            var (column, ambiguousMatches) = ResolveColumnByName(field.Trim(), exactLookup, caseInsensitiveLookup);
            if (ambiguousMatches is not null)
            {
                throw AmbiguousColumn(field, ambiguousMatches);
            }
            if (column is null)
            {
                throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                    $"Field '{field}' was not found on the source table.");
            }
            if (seen.Add(column.Name))
            {
                result.Add(column);
            }
        }

        return result;
    }

    private static (Dictionary<string, ColumnInfo> Exact, Dictionary<string, List<ColumnInfo>> CaseInsensitive) BuildColumnLookups(
        IReadOnlyList<ColumnInfo> columns)
    {
        var exact = new Dictionary<string, ColumnInfo>(StringComparer.Ordinal);
        var caseInsensitive = new Dictionary<string, List<ColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            exact.TryAdd(column.Name, column);
            if (!caseInsensitive.TryGetValue(column.Name, out var group))
            {
                group = [];
                caseInsensitive[column.Name] = group;
            }

            group.Add(column);
        }

        return (exact, caseInsensitive);
    }

    private static (ColumnInfo? Column, IReadOnlyList<string>? AmbiguousMatches) ResolveColumnByName(
        string name,
        Dictionary<string, ColumnInfo> exactLookup,
        Dictionary<string, List<ColumnInfo>> caseInsensitiveLookup)
    {
        if (exactLookup.TryGetValue(name, out var exact))
        {
            return (exact, null);
        }

        if (!caseInsensitiveLookup.TryGetValue(name, out var matches) || matches.Count == 0)
        {
            return (null, null);
        }

        return matches.Count == 1
            ? (matches[0], null)
            : (null, matches.Select(static column => column.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray());
    }

    private static LayerPublishingException AmbiguousColumn(string field, IReadOnlyList<string> matches)
        => new(LayerPublishingErrorKind.Validation,
            $"Field '{field}' is ambiguous because multiple source columns match ignoring case: {string.Join(", ", matches)}.");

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

    private readonly record struct PublishedGeometryField(string Name, MetadataV2FieldType FieldType)
    {
        public bool IsNullable { get; init; } = true;

        public static PublishedGeometryField? Planar(string? column)
            => string.IsNullOrWhiteSpace(column)
                ? null
                : new PublishedGeometryField(column, MetadataV2FieldType.Geometry);

        public static PublishedGeometryField? ForSource(string? column, TableInfo tableInfo)
            => string.IsNullOrWhiteSpace(column)
                ? null
                : new PublishedGeometryField(
                    column,
                    tableInfo.IsGeography
                    && string.Equals(column, tableInfo.GeometryColumn, StringComparison.OrdinalIgnoreCase)
                        ? MetadataV2FieldType.Geography
                        : MetadataV2FieldType.Geometry)
                {
                    IsNullable = tableInfo.Columns
                        .Find(candidate => candidate.Name.Equals(column, StringComparison.OrdinalIgnoreCase))?.IsNullable ?? true
                };
    }

    private static List<LayerFieldInsert> BuildLayerFields(
        List<ColumnInfo> selectedColumns,
        ColumnInfo primaryKeyColumn,
        PublishedGeometryField? geometry,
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
                Domain: fieldDomains.TryGetValue(column.Name, out var domain) ? domain : null)
            { SourceTitle = column.SourceName });
            _ = added.Add(column.Name);
        }

        if (geometry is { } spatial && !added.Contains(spatial.Name))
        {
            fields.Add(new LayerFieldInsert(
                spatial.Name,
                spatial.FieldType,
                null,
                spatial.IsNullable,
                spatial.FieldType == MetadataV2FieldType.Geography ? "Geography" : "Geometry"));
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
            if (field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography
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
        var columnLookup = columns
            .GroupBy(static column => column.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        return fields.Select(field =>
        {
            if (!columnLookup.TryGetValue(field.SourceColumn ?? field.Name, out var column))
            {
                return field;
            }

            if (typePolicy.Map(field.Name, column.DataType) is not (var exact and (MetadataV2FieldType.Decimal or MetadataV2FieldType.TimestampOffset)))
            {
                return field;
            }

            if (exact != MetadataV2FieldType.Decimal)
            {
                return field with { Type = exact };
            }

            var sqlType = FormatNumericSqlType(column.NumericPrecision, column.NumericScale);
            return field with
            {
                Type = exact,
                Precision = column.NumericPrecision,
                Scale = column.NumericScale,
                SqlType = sqlType
            };
        }).ToList();
    }

    private static string? FormatNumericSqlType(int? precision, int? scale) => (precision, scale) switch
    {
        (int p, int s) => string.Create(CultureInfo.InvariantCulture, $"numeric({p},{s})"),
        (int p, null) => string.Create(CultureInfo.InvariantCulture, $"numeric({p})"),
        _ => null
    };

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
