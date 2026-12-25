// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private const string NearestObjectIdColumn = "__honua_object_id";

    // A geodesic order has no index to follow on a mapped table, so its rows are sorted either way.
    private bool ReadsNearestRowsByIndex(FeatureQuery query)
        => IsNearestNeighborQuery(query) && !query.Distinct && _geometryColumn is not null &&
           !ShouldUseGeodesicNearestNeighbor() && query.ResolveNearestNeighborRowLimit().HasValue;

    private void AppendFilteredSource(SqlBuilder sql, FeatureQuery query, Func<IEnumerable<string>> nearestColumns)
    {
        if (ReadsNearestRowsByIndex(query))
        {
            AppendNearestRows(sql, query, nearestColumns());
            return;
        }

        sql.Append(CultureInfo.InvariantCulture, $" FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
    }

    // PostgreSQL 16 follows the spatial index only when distance is the whole sort order.
    // WITH TIES adds the rows that share the last distance, so the caller can order them by key.
    private void AppendNearestRows(SqlBuilder sql, FeatureQuery query, IEnumerable<string> columns)
    {
        var projection = string.Join(", ", columns.Append(_geometryColumn).Distinct(StringComparer.Ordinal));
        sql.Append(CultureInfo.InvariantCulture, $" FROM (SELECT {projection} FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
        var limit = sql.ProbesNextPage ? ResolveRowLimitWithProbe(query) : ResolveRowLimit(query);
        var rows = (long)limit!.Value + query.Offset.GetValueOrDefault();
        sql.Append(CultureInfo.InvariantCulture,
            $" ORDER BY {BuildNearestNeighborOrderExpression(query, sql)} FETCH FIRST ({sql.AddParameter(rows)}) ROWS WITH TIES) AS nearest_rows");
    }

    private void AppendNearestPage(SqlBuilder sql, FeatureQuery query, (PagedSourceColumns Page, List<string> InnerOrder) projection)
    {
        sql.Append(CultureInfo.InvariantCulture, $" FROM (SELECT {string.Join(", ", projection.Page.Columns)}");
        AppendNearestRows(sql, query, BuildPageColumns(sql, query).Columns);
        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", projection.InnerOrder)}");
        AppendPagination(sql, query, sql.ProbesNextPage);
    }
}
