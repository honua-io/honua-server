// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private CoreParameterizedQuery BuildEncodedBinaryQuery(
        string encoderFunction,
        bool includeIndex,
        MetadataV2Object resource,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType)
    {
        GuardVersionedReadSupported(query, "encoded-binary");
        var spatialFilter = query.SpatialFilter;
        var isKnnQuery = spatialFilter.HasValue &&
                         spatialFilter.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor;

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var geometrySelect = _geometryProcessor.GetGeometryOperand(
                geometryStorageType,
                layerSrid: query.SpatialReferenceSrid);

            if (query.OutputSrid.HasValue &&
                (!query.SpatialReferenceSrid.HasValue || query.OutputSrid.Value != query.SpatialReferenceSrid.Value))
            {
                geometrySelect = DatumTransformSql.BuildTransformExpression(
                    geometrySelect, query.OutputSrid.Value, query.OutputDatumTransformation, query.SpatialReferenceSrid);
            }

            if (encoderFunction == GeobufGeometrySql.Encoder)
            {
                geometrySelect = GeobufGeometrySql.KeepRowsWithoutGeometry(geometrySelect, resource);
            }

            sql.Append("SELECT ");
            sql.Append(encoderFunction);
            sql.Append("(q");
            if (includeIndex)
            {
                sql.Append(", true");
            }

            sql.Append(CultureInfo.InvariantCulture, $", '{FeatureQueryEncoding.GeometryColumn}') FROM (SELECT ");
            sql.Append(DatabaseSchema.ObjectIdColumn);
            sql.Append(", ");
            sql.Append(geometrySelect);
            sql.Append(" AS ");
            sql.Append(FeatureQueryEncoding.GeometryColumn);

            AppendEncodedBinaryAttributeColumns(sql, resource, query, ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture, $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");
            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
            AppendOrderByClause(sql, query, ref paramIndex, parameters);
            AppendKnnOrdering(sql, isKnnQuery, spatialFilter, query, geometryStorageType, ref paramIndex);
            AppendPagination(sql, isKnnQuery, query, ref paramIndex);
            sql.Append(") q");

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void AppendEncodedBinaryAttributeColumns(
        StringBuilder sql,
        MetadataV2Object resource,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        foreach (var field in GetEncodedBinaryAttributeFields(resource, query))
        {
            // The value side binds the name as a parameter. The alias side is a real
            // PostgreSQL identifier: quote-safety is necessary but not sufficient because
            // PostgreSQL truncates identifiers beyond 63 bytes. Rejecting the binary
            // projection keeps the encoded schema exact and avoids prefix collisions; the
            // query executor maps this provider validation failure to a client-safe 400.
            if (!IsValidEncodedColumnAlias(field.Name))
            {
                throw new ArgumentException(
                    $"Field name cannot be represented as a PostgreSQL binary projection alias: {field.Name}");
            }

            sql.Append(", ");
            sql.Append(BuildEncodedBinaryAttributeExpression(field, ref paramIndex, parameters));
            sql.Append(" AS ");
            sql.Append(SqlIdentifier.QuoteIdentifier(field.Name));
        }
    }

    internal static IEnumerable<MetadataV2Field> GetEncodedBinaryAttributeFields(MetadataV2Object resource, FeatureQuery query)
    {
        if (query.ExcludeAttributes)
        {
            return [];
        }

        // Field-level security: drop masked columns from the binary-format
        // projection regardless of the requested outFields (fail-secure).
        var maskedFields = ResolveMaskedFields(query);

        if (!query.OutFields.HasValue || query.OutFields.Value.IsDefault)
        {
            return resource.SchemaFields
                .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
                .Where(field => !IsObjectIdField(field.Name))
                .Where(field => !maskedFields.Contains(field.Name));
        }

        var requestedOutFields = query.OutFields.Value;
        if (requestedOutFields.IsEmpty)
        {
            return [];
        }

        var availableFields = resource.SchemaFields
            .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Where(field => !IsObjectIdField(field.Name))
            .Where(field => !maskedFields.Contains(field.Name))
            .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);

        var orderedFields = new List<MetadataV2Field>(requestedOutFields.Length);
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fieldIndex = 0;
        while (fieldIndex < requestedOutFields.Length)
        {
            if (availableFields.TryGetValue(requestedOutFields[fieldIndex], out var field) &&
                emitted.Add(field.Name))
            {
                orderedFields.Add(field);
            }

            fieldIndex++;
        }

        return orderedFields;
    }

    private static string BuildEncodedBinaryAttributeExpression(
        MetadataV2Field field,
        ref int paramIndex,
        List<object> parameters)
    {
        if (field.Type == MetadataV2FieldType.Json)
        {
            return BuildAttributeJsonExpression(field.Name, ref paramIndex, parameters);
        }

        var attributeValue = BuildAttributeValueExpression(field.Name, ref paramIndex, parameters);

        return field.Type switch
        {
            MetadataV2FieldType.Integer => $"NULLIF({attributeValue}, '')::integer",
            MetadataV2FieldType.BigInteger => $"NULLIF({attributeValue}, '')::bigint",
            MetadataV2FieldType.Float => $"NULLIF({attributeValue}, '')::real",
            MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => $"NULLIF({attributeValue}, '')::double precision",
            MetadataV2FieldType.Boolean => $"NULLIF({attributeValue}, '')::boolean",
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => BuildEpochAwareOrderByCast(attributeValue, "timestamptz"),
            MetadataV2FieldType.Date => BuildEpochAwareOrderByCast(attributeValue, "date"),
            MetadataV2FieldType.Time => $"NULLIF({attributeValue}, '')::time",
            MetadataV2FieldType.Uuid => $"NULLIF({attributeValue}, '')::uuid",
            _ => attributeValue
        };
    }

    private static string BuildAttributeJsonExpression(string attributeName, ref int paramIndex, List<object> parameters)
    {
        var fieldParamIndex = paramIndex++;
        parameters.Add(attributeName);
        return $"{DatabaseSchema.AttributesColumn} -> ${fieldParamIndex}";
    }

    private static bool IsObjectIdField(string fieldName)
    {
        var canonicalName = DatabaseSchema.MapFieldName(fieldName);
        return canonicalName.Equals(DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase);
    }

    private CoreParameterizedQuery BuildOptimizedSelectWithWindowCountQuery(
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType,
        string geometrySelect,
        bool aliasGeometry)
    {
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var geometryProjection = aliasGeometry
                ? $"{geometrySelect} AS {FeatureQueryEncoding.GeometryColumn}"
                : geometrySelect;
            var attributesSelect = BuildAttributesSelectExpression(query, ref paramIndex, parameters);
            var featureSource = BuildVersionedFeatureSource(query, "features", ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture, $@"
                SELECT {DatabaseSchema.ObjectIdColumn}, {geometryProjection}, {attributesSelect} AS {DatabaseSchema.AttributesColumn}, COUNT(*) OVER() as {FeatureQueryEncoding.InternalTotalCountColumn}
                FROM {featureSource}
                WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
            AppendOrderByClause(sql, query, ref paramIndex, parameters);

            // Emit LIMIT/OFFSET placeholders only; the pagination values are bound by
            // AddQueryParameters (AddRegularPaginationParameters / AddOffsetParameterIfEmitted),
            // matching the convention every other builder uses via AppendPagination. Adding them
            // to `parameters` here as well double-binds pagination, producing more bound parameters
            // than SQL placeholders and an Npgsql "Parameter '' cannot be null" 500 on WFS
            // GetFeature (which sets both count -> Limit and startIndex -> Offset).
            AppendPagination(sql, isKnnQuery: false, query, ref paramIndex);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }
}
