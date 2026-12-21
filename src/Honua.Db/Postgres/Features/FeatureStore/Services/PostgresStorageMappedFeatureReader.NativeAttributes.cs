// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private const string NativeAttributeAliasPrefix = "__honua_native_attribute_";
    private const string EmptyNativeAttributeJson = "'{}'::jsonb";
    private const string NativeAttributeTypes = """
        ARRAY[
            'pg_catalog.text'::pg_catalog.regtype, 'pg_catalog.varchar'::pg_catalog.regtype,
            'pg_catalog.bpchar'::pg_catalog.regtype,
            'pg_catalog.bool'::pg_catalog.regtype, 'pg_catalog.int2'::pg_catalog.regtype,
            'pg_catalog.int4'::pg_catalog.regtype, 'pg_catalog.int8'::pg_catalog.regtype]
        """;

    private bool TryAppendNativeAttributesProjection(FeatureQuery query, SqlBuilder sql)
    {
        // DISTINCT's existing text equality/order and JSONB storage keep their
        // canonical projection. Native values only come from physical columns.
        if (query.Distinct || query.ExcludeAttributes || !string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
        {
            return false;
        }

        var (nativeFields, jsonFields) = SplitNativeAttributes(GetStatementAttributeFields(sql, query));
        if (nativeFields.Length == 0)
        {
            return false;
        }

        sql.NativeAttributeNames = Array.ConvertAll(nativeFields, static field => field.Name);
        sql.HasJsonAttributeFields = jsonFields.Length != 0;
        var json = jsonFields.Length == 0
            ? EmptyNativeAttributeJson
            : BuildAttributesJsonbExpression(jsonFields, useMapping: true, sql.AddParameter);
        var sourceType = sql.IsFeaturePage && sql.HasJsonAttributeFields && CanCheckPageAttributeTypes(query, sql)
            ? DirectPageSourceType(query, nativeFields)
            : null;
        if (sourceType is null)
        {
            AppendNativeAttributeFallback(sql, nativeFields, json);
            return true;
        }

        // Check the live row type once per page, reusing the JSON binds on schema drift.
        AppendNativeTypeCheck(sql, nativeFields, sourceType);
        sql.Append(CultureInfo.InvariantCulture, json).Append(" ELSE ");
        AppendNativeAttributeFallback(sql, nativeFields, json);
        sql.Append(CultureInfo.InvariantCulture, " END");
        return true;
    }

    private bool CanCheckPageAttributeTypes(FeatureQuery query, SqlBuilder sql) =>
        _resource.ReadGeometryType() switch
        {
            MetadataV2GeometryType.Point => query.SpatialFilter is null,
            // The first-page total rejoin also projects the physical columns unchanged.
            // Ordinary streams can include a probe in Limit. Counted streams and buffered pages add it in SQL.
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString or
                MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon =>
                _layerDiscriminatorColumn is null && !query.IncludeReadStateToken &&
                query.Offset.GetValueOrDefault() == 0 &&
                query.Limit <= MaxBoundedSpatialPlanLimit + (sql.ProbesNextPage ? 0 : 1),
            _ => false
        };

    private static void AppendNativeTypeCheck(SqlBuilder sql, MetadataV2Field[] nativeFields, string sourceType)
    {
        var statement = sql.Append(CultureInfo.InvariantCulture, "CASE WHEN (SELECT ARRAY[");
        var separator = string.Empty;
        foreach (var field in nativeFields)
        {
            statement.Append(separator).Append(CultureInfo.InvariantCulture,
                $"pg_catalog.pg_typeof((NULL::{sourceType}).{QuoteSourceColumn(field)})");
            separator = ", ";
        }

        statement.Append(CultureInfo.InvariantCulture, $"] OPERATOR(pg_catalog.<@) {NativeAttributeTypes}) THEN ");
    }

    private static (MetadataV2Field[] Native, MetadataV2Field[] Json) SplitNativeAttributes(MetadataV2Field[] fields)
    {
        var names = new HashSet<string>(fields.Length, StringComparer.OrdinalIgnoreCase);
        var nativeCount = 0;
        foreach (var field in fields)
        {
            // Case collisions must keep JSONB key order for the case-insensitive result dictionary.
            if (!names.Add(field.Name))
            {
                return ([], fields);
            }

            if (IsNativeAttribute(field))
            {
                nativeCount++;
            }
        }

        // Leave room for the header and optional distance in PostgreSQL's 1664-column result.
        if (nativeCount is 0 or > 1660)
        {
            return ([], fields);
        }

        return nativeCount == fields.Length ? (fields, []) : SplitMixedAttributes(fields, nativeCount);
    }

    private static (MetadataV2Field[] Native, MetadataV2Field[] Json) SplitMixedAttributes(
        MetadataV2Field[] fields, int nativeCount)
    {
        var native = new MetadataV2Field[nativeCount];
        var json = new MetadataV2Field[fields.Length - nativeCount];
        var nativeIndex = 0;
        var jsonIndex = 0;
        foreach (var field in fields)
        {
            if (IsNativeAttribute(field))
            {
                native[nativeIndex++] = field;
            }
            else
            {
                json[jsonIndex++] = field;
            }
        }

        return (native, json);
    }

    private static bool IsNativeAttribute(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.String or MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger or MetadataV2FieldType.Boolean;

    private static void AppendNativeAttributeFallback(SqlBuilder sql, MetadataV2Field[] nativeFields, string json)
    {
        sql.Append(CultureInfo.InvariantCulture, "(").Append(json);
        foreach (var field in nativeFields)
        {
            var column = QuoteSourceColumn(field);
            var key = sql.AddParameter(field.Name);
            // Match actual database types, not stale publication hints. Unknown,
            // floating, numeric, temporal, domain and other types retain exactly
            // the PostgreSQL JSON representation and scalar conversion. There
            // is no catalogue round trip or retry of a successfully read query.
            sql.Append(CultureInfo.InvariantCulture, " || ").Append(CultureInfo.InvariantCulture, $"""
                CASE WHEN pg_catalog.pg_typeof({column}) OPERATOR(pg_catalog.=) ANY ({NativeAttributeTypes})
                THEN {EmptyNativeAttributeJson} ELSE jsonb_build_object({key}::text, {column}) END
                """);
        }

        sql.Append(CultureInfo.InvariantCulture, ")");
    }

    private void AppendNativeAttributeSelect(SqlBuilder sql)
    {
        for (var i = 0; i < sql.NativeAttributeNames.Length; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, ", ").Append(QuoteFieldColumn(sql.NativeAttributeNames[i]))
                .Append(" AS ").Append(NativeAttributeAliasPrefix).Append(i.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static NativeAttributeDecoder? BindNativeAttributeDecoder(SqlBuilder sql, NpgsqlDataReader reader)
    {
        if (sql.NativeAttributeNames.Length == 0)
        {
            return null;
        }

        var firstOrdinal = reader.FieldCount - sql.NativeAttributeNames.Length;
        if (firstOrdinal < 3)
        {
            throw new InvalidOperationException("Native attribute columns are missing from the feature result.");
        }

        var columns = new NativeAttributeColumn[sql.NativeAttributeNames.Length];
        var hasJsonFallback = sql.HasJsonAttributeFields;
        for (var i = 0; i < columns.Length; i++)
        {
            var ordinal = firstOrdinal + i;
            if (!reader.GetName(ordinal).Equals(NativeAttributeAliasPrefix + i.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Native attribute result columns do not match the query projection.");
            }

            var type = reader.GetPostgresType(ordinal);
            var kind = type.Namespace == "pg_catalog" ? type.InternalName switch
            {
                "text" or "varchar" or "bpchar" => NativeAttributeKind.Text,
                "bool" => NativeAttributeKind.Boolean,
                "int2" => NativeAttributeKind.Int16,
                "int4" => NativeAttributeKind.Int32,
                "int8" => NativeAttributeKind.Int64,
                _ => NativeAttributeKind.JsonFallback
            } : NativeAttributeKind.JsonFallback;
            hasJsonFallback |= kind == NativeAttributeKind.JsonFallback;
            columns[i] = new NativeAttributeColumn(sql.NativeAttributeNames[i], ordinal, kind);
        }

        return new NativeAttributeDecoder(columns, hasJsonFallback);
    }

    private static bool IsNativeCachedResultTypeChange(PostgresException exception)
        => Honua.Db.Postgres.Features.Infrastructure.Caching.PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception);

    private enum NativeAttributeKind
    {
        JsonFallback,
        Text,
        Boolean,
        Int16,
        Int32,
        Int64
    }

    private readonly record struct NativeAttributeColumn(string Name, int Ordinal, NativeAttributeKind Kind);

    private sealed class NativeAttributeDecoder(NativeAttributeColumn[] columns, bool hasJsonFallback)
    {
        public bool HasJsonFallback { get; } = hasJsonFallback;

        public int FirstOrdinal { get; } = columns[0].Ordinal;

        public void ReadInto(NpgsqlDataReader reader, Dictionary<string, object?> destination)
        {
            foreach (var column in columns)
            {
                if (column.Kind == NativeAttributeKind.JsonFallback)
                {
                    // The shared JSON reader has already populated this field,
                    // including SQL NULL and independently owned nested values.
                    continue;
                }

                if (reader.IsDBNull(column.Ordinal))
                {
                    destination[column.Name] = null;
                    continue;
                }

                // JSON's existing scalar contract represents every in-range
                // integral value as Int64, including physical smallint/integer.
                destination[column.Name] = column.Kind switch
                {
                    NativeAttributeKind.Text => reader.GetString(column.Ordinal),
                    NativeAttributeKind.Boolean => reader.GetBoolean(column.Ordinal),
                    NativeAttributeKind.Int16 => (long)reader.GetInt16(column.Ordinal),
                    NativeAttributeKind.Int32 => (long)reader.GetInt32(column.Ordinal),
                    NativeAttributeKind.Int64 => reader.GetInt64(column.Ordinal),
                    _ => throw new InvalidOperationException("Unexpected native attribute decoder.")
                };
            }
        }
    }
}
