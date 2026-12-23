// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    public CoreParameterizedQuery BuildTopFeaturesQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "top-features");
        if (!query.TopFilter.HasValue)
        {
            throw new ArgumentException("TopFilter must be specified for a top features query.", nameof(query));
        }

        var topFilter = query.TopFilter.Value;
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();

            // Build outer SELECT * FROM (inner subquery with ROW_NUMBER) WHERE rn <= topCount
            sql.Append("SELECT sub.* FROM (SELECT ");

            // Select columns: objectid, geometry, attributes (must match ReadFeatureAsync ordinal positions)
            sql.Append(DatabaseSchema.ObjectIdColumn);

            // Honor outSR (query.OutputSrid) by routing geometry through the shared
            // geometry-select expression, which applies ST_Transform when an output SRID
            // is requested AND preserves Z/M through ST_AsEWKB when the query asks
            // for it — mirroring the normal query path. The shared expression
            // already chooses ST_AsEWKB vs ST_AsBinary based on query.IncludeZ/IncludeM.
            sql.Append(", ");
            sql.Append(_geometryProcessor.GetGeometrySelectExpression(geometryStorageType, query));

            // Use the same provider-side projection as every other feature read. This
            // is security-sensitive: selecting the raw jsonb column here would bypass
            // both enforced field masks and the requested outFields projection.
            sql.Append(", ");
            sql.Append(BuildAttributesSelectExpression(query, ref paramIndex, parameters));

            // Add ROW_NUMBER() OVER (PARTITION BY ... ORDER BY ...)
            sql.Append(", ROW_NUMBER() OVER (PARTITION BY ");
            AppendFieldList(sql, topFilter.GroupByFields);
            sql.Append(" ORDER BY ");
            var (rankingTerms, nextParamIndex) = BuildCallerOrderTerms(topFilter.OrderByFields, paramIndex, parameters);
            paramIndex = nextParamIndex;
            if (!HasObjectIdOrdering(topFilter.OrderByFields))
            {
                rankingTerms.Add($"{DatabaseSchema.ObjectIdColumn} ASC");
            }

            sql.Append(string.Join(", ", rankingTerms));
            sql.Append(") AS rn");

            // FROM table WHERE layer_id = $1
            sql.Append(CultureInfo.InvariantCulture,
                $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            // Append additional filters
            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            // Close subquery and filter by row number
            var topCountParameter = paramIndex++;
            parameters.Add(topFilter.TopCount);
            sql.Append(CultureInfo.InvariantCulture,
                $") sub WHERE sub.rn <= ${topCountParameter}");

            // LIMIT/OFFSET without an outer ORDER BY can skip or repeat groups. rn is the
            // window ordinal and objectid is the first projected column, so both are
            // addressable on sub.* without changing the reader shape.
            if (query.Limit.HasValue || query.Offset.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture,
                    $" ORDER BY sub.rn, sub.{DatabaseSchema.ObjectIdColumn}");
            }

            // resultRecordCount / resultOffset paging. The LIMIT/OFFSET values are bound by
            // AddQueryParameters (AddRegularPaginationParameters / AddOffsetParameterIfEmitted)
            // after the where/topCount parameters, so the placeholders must be the trailing
            // ones and emitted only when the corresponding value is present, keeping the bound
            // parameter count aligned with the placeholders.
            if (query.Limit.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" LIMIT ${paramIndex++}");
            }

            if (query.Offset.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" OFFSET ${paramIndex}");
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildTopFeaturesCountQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "top-features");
        if (!query.TopFilter.HasValue)
        {
            throw new ArgumentException("TopFilter must be specified for a top features query.", nameof(query));
        }

        var topFilter = query.TopFilter.Value;
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 3;
            var parameters = new List<object> { topFilter.TopCount };

            sql.Append("SELECT COALESCE(SUM(LEAST(sub.cnt, $2)), 0)::bigint FROM (SELECT COUNT(*) AS cnt FROM ");
            sql.Append(_tableName);
            sql.Append(CultureInfo.InvariantCulture, $" WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            sql.Append(" GROUP BY ");
            AppendFieldList(sql, topFilter.GroupByFields);
            sql.Append(") sub");

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void AppendFieldList(StringBuilder sql, ImmutableArray<string> fields)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            if (!IsValidFieldName(fields[i]))
            {
                throw new ArgumentException($"Invalid field name: {fields[i]}");
            }

            sql.Append(GetFieldExpression(fields[i]));
        }
    }
}
