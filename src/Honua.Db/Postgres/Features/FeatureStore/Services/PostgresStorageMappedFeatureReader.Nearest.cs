// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private const string NearestObjectIdColumn = "__honua_object_id";

    private bool ReadsNearestRowsByIndex(FeatureQuery query)
        => IsNearestNeighborQuery(query) && !query.Distinct && _geometryColumn is not null &&
           query.ResolveNearestNeighborRowLimit().HasValue;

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
    // For geographic layers, probe candidates with the geometry index (<->), bound the true k-th
    // spheroid ST_Distance, and fetch all rows inside that expanded geographic envelope so final
    // spheroid ordering stays exact. On shared mapped tables, skip the index probe for small layers.
    private sealed class NearestRowsSpec
    {
        public required string Projection { get; init; }
        public required long Rows { get; init; }
    }

    private void AppendNearestRows(SqlBuilder sql, FeatureQuery query, IEnumerable<string> columns)
    {
        var projection = string.Join(", ", columns.Append(_geometryColumn).Distinct(StringComparer.Ordinal));
        var limit = sql.ProbesNextPage ? ResolveRowLimitWithProbe(query) : ResolveRowLimit(query);
        var rows = (long)limit!.Value + query.Offset.GetValueOrDefault();

        if (!ShouldUseGeodesicNearestNeighbor())
        {
            sql.Append(CultureInfo.InvariantCulture, $" FROM (SELECT {projection} FROM {BuildFeatureSource(query, sql)}");
            AppendFilter(sql, query);
            sql.Append(CultureInfo.InvariantCulture,
                $" ORDER BY {BuildNearestNeighborOrderExpression(query, sql)} FETCH FIRST ({sql.AddParameter(rows)}) ROWS WITH TIES) AS nearest_rows");
            return;
        }

        AppendGeodesicNearestRows(sql, query, new NearestRowsSpec { Projection = projection, Rows = rows });
    }

    private void AppendGeodesicNearestRows(SqlBuilder sql, FeatureQuery query, NearestRowsSpec spec)
    {
        var source = BuildFeatureSource(query, sql);
        var conditions = BuildFilterConditions(sql, query);
        var where = conditions.Count > 0 ? $" WHERE {string.Join(" AND ", conditions)}" : string.Empty;
        var andPrefix = conditions.Count > 0 ? " AND " : " WHERE ";
        var geometryColumn = $"{_geometryColumn}::geometry";
        var filterGeometry = BuildFilterGeometryExpression(query, sql);
        var distanceBound = FeatureQueryBuilder.BuildGeodesicDistanceBoundExpression($"MAX({BuildGeodesicDistanceExpression(geometryColumn, filterGeometry)})");
        var rowsParam = sql.AddParameter(spec.Rows);
        var envelope = BuildEnvelopeCondition(geometryColumn, filterGeometry);

        var probeCte =
            $"SELECT {distanceBound} AS __honua_probe_max_d FROM (SELECT {_geometryColumn} FROM {source}{where}";
        if (_layerDiscriminatorColumn is not null && _layerDiscriminatorValue is not null)
        {
            var minRows = FeatureQueryBuilder.GeodesicIndexMinRows;
            sql.Append(CultureInfo.InvariantCulture,
                $" FROM (WITH __honua_is_large AS MATERIALIZED (SELECT count(*) >= {minRows} AS large FROM (SELECT 1 FROM {source}{where} LIMIT {minRows}) AS __honua_size), " +
                $"__honua_probe AS MATERIALIZED ({probeCte}{andPrefix}(SELECT large FROM __honua_is_large) ORDER BY {geometryColumn} <-> {filterGeometry} FETCH FIRST ({rowsParam}) ROWS WITH TIES) AS __honua_knn) " +
                $"SELECT {spec.Projection} FROM {source}, __honua_probe{where}{andPrefix}(SELECT large FROM __honua_is_large) AND {envelope} " +
                $"UNION ALL SELECT {spec.Projection} FROM {source}{where}{andPrefix}NOT (SELECT large FROM __honua_is_large)) AS nearest_rows");
            return;
        }

        sql.Append(CultureInfo.InvariantCulture,
            $" FROM (WITH __honua_probe AS MATERIALIZED ({probeCte} ORDER BY {geometryColumn} <-> {filterGeometry} FETCH FIRST ({rowsParam}) ROWS WITH TIES) AS __honua_knn) " +
            $"SELECT {spec.Projection} FROM {source}, __honua_probe{where}{andPrefix}{envelope}) AS nearest_rows");
    }

    private string BuildEnvelopeCondition(string geometryColumn, string filterGeometry)
        => FeatureQueryBuilder.BuildGeographicEnvelopeCondition(new FeatureQueryBuilder.GeographicEnvelopeRequest
        {
            GeometryExpression = geometryColumn,
            FilterGeometry = filterGeometry,
            MaxDistanceExpression = "__honua_probe.__honua_probe_max_d",
            StorageSrid = _storageSrid
        });

    private void AppendNearestPage(SqlBuilder sql, FeatureQuery query, (PagedSourceColumns Page, List<string> InnerOrder) projection)
    {
        sql.Append(CultureInfo.InvariantCulture, $" FROM (SELECT {string.Join(", ", projection.Page.Columns)}");
        AppendNearestRows(sql, query, BuildPageColumns(sql, query).Columns);
        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", projection.InnerOrder)}");
        AppendPagination(sql, query, sql.ProbesNextPage);
    }
}
