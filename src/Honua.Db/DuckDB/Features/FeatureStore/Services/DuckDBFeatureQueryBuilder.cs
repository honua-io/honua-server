// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Features.FeatureStore.Services;

internal sealed partial class DuckDBFeatureQueryBuilder : IFeatureQueryBuilder
{
    private readonly DuckDBLayerRegistry _layerRegistry;

    public DuckDBFeatureQueryBuilder(DuckDBLayerRegistry layerRegistry)
    {
        _layerRegistry = layerRegistry ?? throw new ArgumentNullException(nameof(layerRegistry));
    }

    public ParameterizedQuery BuildSelectQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var geometryExpr = BuildGeometryWkbExpression(mapping, query);
        var columnsExpr = BuildAttributeColumnsExpression(mapping, query);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {mapping.QuotedObjectIdColumn}, {geometryExpr}");

        if (!string.IsNullOrEmpty(columnsExpr))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {columnsExpr}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendOrderByClause(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildProjectedPointQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var geomExpr = BuildTransformedGeometryExpression(mapping, query);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT ST_X({geomExpr}) AS x, ST_Y({geomExpr}) AS y FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildObjectIdsQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {mapping.QuotedObjectIdColumn} FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendOrderByClause(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildSelectFlatGeobufQuery(
        MetadataV2Object resource,
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException("DuckDB provider does not support native FlatGeobuf encoding.");
    }

    public ParameterizedQuery BuildSelectGeobufQuery(
        MetadataV2Object resource,
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException("DuckDB provider does not support native Geobuf encoding.");
    }

    public ParameterizedQuery BuildSelectGmlQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        // DuckDB spatial does not have ST_AsGML; return WKB and let server-side NTS convert
        return BuildEncodedGeometrySelectQuery(layerId, query, "ST_AsText");
    }

    public ParameterizedQuery BuildSelectGeoJsonQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        return BuildEncodedGeometrySelectQuery(layerId, query, "ST_AsGeoJSON");
    }

    public ParameterizedQuery BuildSelectKmlQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        // DuckDB spatial does not have ST_AsKML; return WKT and let server-side NTS convert
        return BuildEncodedGeometrySelectQuery(layerId, query, "ST_AsText");
    }

    public ParameterizedQuery BuildCountQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT COUNT(*) FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildOptimizedSelectQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var geometryExpr = BuildGeometryWkbExpression(mapping, query);
        var columnsExpr = BuildAttributeColumnsExpression(mapping, query);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {mapping.QuotedObjectIdColumn}, {geometryExpr}");

        if (!string.IsNullOrEmpty(columnsExpr))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {columnsExpr}");
        }

        sb.Append(CultureInfo.InvariantCulture,
            $", COUNT(*) OVER() AS {DuckDBQueryEncoding.InternalTotalCountColumn}");

        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendOrderByClause(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildOptimizedSelectGmlQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        return BuildOptimizedEncodedSelectQuery(layerId, query, "ST_AsText");
    }

    public ParameterizedQuery BuildOptimizedSelectGeoJsonQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        return BuildOptimizedEncodedSelectQuery(layerId, query, "ST_AsGeoJSON");
    }

    public ParameterizedQuery BuildOptimizedSelectKmlQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        return BuildOptimizedEncodedSelectQuery(layerId, query, "ST_AsText");
    }

    public ParameterizedQuery BuildExtentQuery(
        int layerId,
        FeatureQuery? query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        var effectiveQuery = query ?? new FeatureQuery();
        GuardUnsupportedQueryFeatures(effectiveQuery);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var geomExpr = BuildTransformedGeometryExpression(mapping, effectiveQuery);

        sb.Append(CultureInfo.InvariantCulture,
            $"""
            SELECT MIN(ST_XMin({geomExpr})),
                   MIN(ST_YMin({geomExpr})),
                   MAX(ST_XMax({geomExpr})),
                   MAX(ST_YMax({geomExpr}))
            FROM {mapping.QuotedTableName}
            WHERE {mapping.QuotedGeometryColumn} IS NOT NULL
            """);

        AppendWhereClause(sb, mapping, effectiveQuery, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, effectiveQuery, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildTemporalExtentQuery(
        int layerId,
        string fieldName,
        TemporalPropertyType propertyType)
        => BuildTemporalExtentQuery(layerId, fieldName, propertyType, new FeatureQuery());

    public ParameterizedQuery BuildTemporalExtentQuery(
        int layerId,
        string fieldName,
        TemporalPropertyType propertyType,
        FeatureQuery query)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        ValidateFieldName(fieldName);
        var resolvedField = ResolveDeclaredField(fieldName, mapping, "temporal extent");

        var fieldExpression = DuckDBExternalSourceSql.QuoteIdentifier(resolvedField);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"""
            SELECT MIN({fieldExpression}) AS min_value, MAX({fieldExpression}) AS max_value
            FROM {mapping.QuotedTableName}
            WHERE {fieldExpression} IS NOT NULL
            """);

        var parameters = new List<object>();
        var paramIndex = 1;
        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildStatisticsQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        if (!query.OutStatistics.HasValue || query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            return new ParameterizedQuery($"SELECT 1 WHERE FALSE", []);
        }

        var statisticColumnsExpr = BuildStatisticColumns(mapping, query.OutStatistics);

        var groupByColumns = new List<string>();
        if (query.GroupByFields.HasValue && !query.GroupByFields.Value.IsDefaultOrEmpty)
        {
            foreach (var field in query.GroupByFields.Value)
            {
                ValidateFieldName(field);
                var resolved = ResolveDeclaredField(field, mapping, "GROUP BY");
                groupByColumns.Add(DuckDBExternalSourceSql.QuoteIdentifier(resolved));
            }
        }

        sb.Append("SELECT ");
        if (groupByColumns.Count > 0)
        {
            sb.Append(string.Join(", ", groupByColumns));
            sb.Append(", ");
        }

        sb.Append(statisticColumnsExpr);
        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);

        if (groupByColumns.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" GROUP BY {string.Join(", ", groupByColumns)}");
        }

        AppendStatisticsHavingClause(sb, mapping, query, ref paramIndex, parameters);
        AppendStatisticsOrderByClause(sb, query.OrderBy, query.OutStatistics.Value, query.GroupByFields);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private static void AppendStatisticsHavingClause(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        var nextParamIndex = paramIndex;
        RelationalFeatureStoreHelpers.AppendStatisticsHaving(new StatisticsHavingRequest
        {
            Sql = sb,
            FieldScope = new DeclaredFieldScope
            {
                LayerId = mapping.LayerId,
                PrimaryKeyColumn = mapping.ObjectIdColumn,
                GeometryColumn = mapping.GeometryColumn,
                AttributeColumns = mapping.AttributeColumns,
            },
            Query = query,
            QuoteAttribute = static field =>
            {
                ValidateFieldName(field);
                return DuckDBExternalSourceSql.QuoteIdentifier(field);
            },
            AddParameter = value =>
            {
                var marker = "$" + (nextParamIndex++).ToString(CultureInfo.InvariantCulture);
                parameters.Add(value);
                return marker;
            },
            FormatStatistic = FormatStatisticExpression,
            FormatOperator = FormatHavingOperator,
        });
        paramIndex = nextParamIndex;
    }

    private static void AppendStatisticsOrderByClause(
        StringBuilder sb,
        System.Collections.Immutable.ImmutableArray<OrderByClause>? orderBy,
        System.Collections.Immutable.ImmutableArray<StatisticDefinition> statistics,
        System.Collections.Immutable.ImmutableArray<string>? groupByFields)
    {
        if (!orderBy.HasValue || orderBy.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var terms = new List<string>();
        foreach (var clause in orderBy.Value)
        {
            var expression = ResolveStatisticsOrderByExpression(clause.Field, statistics, groupByFields);
            terms.Add($"{expression} {(clause.Ascending ? "ASC" : "DESC")}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", terms)}");
    }

    private static string ResolveStatisticsOrderByExpression(
        string field,
        System.Collections.Immutable.ImmutableArray<StatisticDefinition> statistics,
        System.Collections.Immutable.ImmutableArray<string>? groupByFields)
    {
        foreach (var stat in statistics)
        {
            if (stat.OutStatisticFieldName.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                ValidateOutputAlias(stat.OutStatisticFieldName);
                return DuckDBExternalSourceSql.QuoteIdentifier(stat.OutStatisticFieldName);
            }
        }

        if (groupByFields.HasValue && !groupByFields.Value.IsDefaultOrEmpty)
        {
            foreach (var groupByField in groupByFields.Value)
            {
                if (groupByField.Equals(field, StringComparison.OrdinalIgnoreCase))
                {
                    ValidateFieldName(groupByField);
                    return DuckDBExternalSourceSql.QuoteIdentifier(groupByField);
                }
            }
        }

        throw new ArgumentException(
            $"Invalid statistics order-by field name: {field}. Aggregate ordering must name a declared statistic alias or group-by field.");
    }

    public ParameterizedQuery BuildTopFeaturesQuery(
        int layerId,
        FeatureQuery query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        if (query.TopFilter is not { } topFilter)
        {
            return BuildSelectQuery(layerId, query, geometryStorageType);
        }

        var groupByResolved = new List<string>(topFilter.GroupByFields.Length);
        foreach (var field in topFilter.GroupByFields)
        {
            ValidateFieldName(field);
            groupByResolved.Add(ResolveDeclaredField(field, mapping, "GROUP BY"));
        }

        var orderByExprs = new List<string>(topFilter.OrderByFields.Length);
        foreach (var orderBy in topFilter.OrderByFields)
        {
            ValidateFieldName(orderBy.Field);
            var resolved = ResolveDeclaredField(orderBy.Field, mapping, "ORDER BY");
            var dir = orderBy.Ascending ? "ASC" : "DESC";
            orderByExprs.Add($"{DuckDBExternalSourceSql.QuoteIdentifier(resolved)} {dir}");
        }

        var geometryExpr = BuildGeometryWkbExpression(mapping, query);
        var columnsExpr = BuildAttributeColumnsExpression(mapping, query);
        var partitionFields = string.Join(", ", groupByResolved.Select(DuckDBExternalSourceSql.QuoteIdentifier));

        var orderByStr = string.Join(", ", orderByExprs);

        sb.Append(CultureInfo.InvariantCulture,
            $"""
            SELECT {mapping.QuotedObjectIdColumn}, {geometryExpr}
            """);
        if (!string.IsNullOrEmpty(columnsExpr))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {columnsExpr}");
        }

        sb.Append(CultureInfo.InvariantCulture,
            $"""
             FROM (
                SELECT *, ROW_NUMBER() OVER(PARTITION BY {partitionFields} ORDER BY {orderByStr}) AS rn
                FROM {mapping.QuotedTableName}
                WHERE 1=1
            """);

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);

        sb.Append(CultureInfo.InvariantCulture,
            $") AS ranked WHERE ranked.rn <= {topFilter.TopCount}");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildDateBinsQuery(
        int layerId,
        FeatureQuery query,
        DateBinDefinition dateBin,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        ValidateFieldName(dateBin.BinField);
        var fieldExpr = DuckDBExternalSourceSql.QuoteIdentifier(
            ResolveDeclaredField(dateBin.BinField, mapping, "date bin"));

        string binExpr;
        if (dateBin.IsCalendarBin && dateBin.CalendarUnit != null)
        {
            var truncUnit = ValidateCalendarUnit(dateBin.CalendarUnit);
            binExpr = $"date_trunc('{truncUnit}', {fieldExpr})";
        }
        else if (dateBin.FixedInterval.HasValue)
        {
            var intervalSeconds = (long)dateBin.FixedInterval.Value.TotalSeconds;
            if (intervalSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(dateBin),
                    dateBin.FixedInterval.Value,
                    "Date bin FixedInterval must be at least one second.");
            }

            binExpr = $"date_trunc('second', {fieldExpr} - INTERVAL '{intervalSeconds} seconds' * (EXTRACT(EPOCH FROM {fieldExpr}) / {intervalSeconds} - FLOOR(EXTRACT(EPOCH FROM {fieldExpr}) / {intervalSeconds})))";
        }
        else
        {
            throw new ArgumentException("Date bin must specify either CalendarUnit or FixedInterval.");
        }

        var statisticColumns = BuildStatisticColumns(mapping, dateBin.OutStatistics);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {binExpr} AS bin_start");

        if (!string.IsNullOrEmpty(statisticColumns))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {statisticColumns}");
        }
        else
        {
            sb.Append(", COUNT(*) AS count");
        }

        sb.Append(CultureInfo.InvariantCulture,
            $" FROM {mapping.QuotedTableName} WHERE {fieldExpr} IS NOT NULL");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);

        sb.Append(CultureInfo.InvariantCulture, $" GROUP BY {binExpr} ORDER BY bin_start");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition binDefinition,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        ValidateFieldName(binDefinition.Field);
        var fieldExpr = DuckDBExternalSourceSql.QuoteIdentifier(
            ResolveDeclaredField(binDefinition.Field, mapping, "bin"));

        if (binDefinition.Type == BinType.Date && binDefinition.DateBin is { } dateBinDef)
        {
            return BuildDateBinsQuery(layerId, query, dateBinDef, geometryStorageType);
        }

        string binExpr;
        if (binDefinition.Type == BinType.FixedInterval && binDefinition.IntervalSize.HasValue)
        {
            var intervalSize = binDefinition.IntervalSize.Value;
            if (!double.IsFinite(intervalSize) || intervalSize <= 0)
            {
                throw new ArgumentException(
                    $"Invalid IntervalSize: {intervalSize.ToString(CultureInfo.InvariantCulture)}. IntervalSize must be a finite, positive value.");
            }

            var start = binDefinition.IntervalStart ?? 0;
            if (!double.IsFinite(start))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(binDefinition),
                    start,
                    "IntervalStart must be a finite value.");
            }

            binExpr = $"FLOOR(({fieldExpr} - {start.ToString(CultureInfo.InvariantCulture)}) / {binDefinition.IntervalSize.Value.ToString(CultureInfo.InvariantCulture)}) * {binDefinition.IntervalSize.Value.ToString(CultureInfo.InvariantCulture)} + {start.ToString(CultureInfo.InvariantCulture)}";
        }
        else
        {
            binExpr = fieldExpr;
        }

        var statisticColumns = BuildStatisticColumns(mapping, binDefinition.OutStatistics);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {binExpr} AS bin_value");

        if (!string.IsNullOrEmpty(statisticColumns))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {statisticColumns}");
        }
        else
        {
            sb.Append(", COUNT(*) AS count");
        }

        sb.Append(CultureInfo.InvariantCulture,
            $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);

        sb.Append(CultureInfo.InvariantCulture, $" GROUP BY {binExpr} ORDER BY bin_value");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildMvtTileQuery(
        int layerId, int x, int y, int z,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry,
        Honua.Core.Features.Tiles.GridGeometry? gridGeometry = null)
    {
        throw new NotSupportedException("DuckDB provider does not support native MVT tile generation (no ST_AsMVT).");
    }

    public ParameterizedQuery BuildH3AggregationQuery(
        int layerId,
        FeatureQuery query,
        H3AggregationQuery h3Query,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        h3Query.RejectSummaryDefinitions();
        GuardUnsupportedQueryFeatures(query);

        if (h3Query.Resolution is < H3AggregationQuery.MinResolution or > H3AggregationQuery.MaxResolution)
        {
            throw new ArgumentOutOfRangeException(
                nameof(h3Query),
                $"H3 resolution must be between {H3AggregationQuery.MinResolution} and {H3AggregationQuery.MaxResolution}.");
        }

        if (h3Query.KRingDistance is < 0 or > H3AggregationQuery.MaxKRingDistance)
        {
            throw new ArgumentOutOfRangeException(
                nameof(h3Query),
                $"H3 k-ring distance must be between 0 and {H3AggregationQuery.MaxKRingDistance}.");
        }

        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var resParam = $"${paramIndex++}";
        parameters.Add(h3Query.Resolution);

        var geoExpr = mapping.Srid != SpatialConstants.DefaultSrid
            ? $"ST_Transform({mapping.QuotedGeometryColumn}, 'EPSG:{mapping.Srid}', 'EPSG:{SpatialConstants.DefaultSrid}', always_xy := true)"
            : mapping.QuotedGeometryColumn;
        var centroidExpr = $"ST_Centroid({geoExpr})";
        var h3CellExpr = $"h3_latlng_to_cell(ST_Y({centroidExpr}), ST_X({centroidExpr}), {resParam})";

        var polyfillCteLength = 0;
        if (h3Query.PolyfillGeometry is { Length: > 0 })
        {
            var polyfillSrid = h3Query.PolyfillSrid ?? query.SpatialReferenceSrid ?? SpatialConstants.DefaultSrid;
            var polyParam = $"${paramIndex++}";
            parameters.Add(h3Query.PolyfillGeometry);
            var polyGeom = polyfillSrid != SpatialConstants.DefaultSrid
                ? $"ST_Transform(ST_GeomFromWKB({polyParam}), 'EPSG:{polyfillSrid}', 'EPSG:{SpatialConstants.DefaultSrid}', always_xy := true)"
                : $"ST_GeomFromWKB({polyParam})";
            sb.Append(CultureInfo.InvariantCulture,
                $"WITH polyfill_cells AS (SELECT UNNEST(h3_polygon_wkt_to_cells(ST_AsText({polyGeom}), {resParam})) AS cell)");
            polyfillCteLength = sb.Length;
            sb.Append(' ');
        }

        var hasKRing = h3Query.KRingDistance is > 0;
        sb.Append(hasKRing
            ? "SELECT _h3cell, h3_h3_to_string(_h3cell) AS \"cellIndex\", ST_AsGeoJSON(ST_GeomFromText(h3_cell_to_boundary_wkt(_h3cell))) AS \"cellGeometry\""
            : "SELECT h3_h3_to_string(_h3cell) AS \"cellIndex\", ST_AsGeoJSON(ST_GeomFromText(h3_cell_to_boundary_wkt(_h3cell))) AS \"cellGeometry\"");
        AppendH3StatisticsColumns(sb, mapping, h3Query);

        sb.Append(CultureInfo.InvariantCulture,
            $" FROM (SELECT *, {h3CellExpr} AS _h3cell FROM {mapping.QuotedTableName} WHERE {mapping.QuotedGeometryColumn} IS NOT NULL");
        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        sb.Append(") _src");

        if (polyfillCteLength > 0)
        {
            sb.Append(" WHERE _h3cell IN (SELECT cell FROM polyfill_cells)");
        }

        sb.Append(" GROUP BY _h3cell");

        if (hasKRing)
        {
            var innerSql = sb.ToString();
            sb.Clear();
            if (polyfillCteLength > 0)
            {
                sb.Append(innerSql[..polyfillCteLength]);
                sb.Append(", aggregated AS (");
                sb.Append(innerSql[(polyfillCteLength + 1)..]);
            }
            else
            {
                sb.Append("WITH aggregated AS (");
                sb.Append(innerSql);
            }

            var kRingParam = $"${paramIndex++}";
            parameters.Add(h3Query.KRingDistance!.Value);
            sb.Append(") SELECT h3_h3_to_string(neighbor) AS \"cellIndex\", ST_AsGeoJSON(ST_GeomFromText(h3_cell_to_boundary_wkt(neighbor))) AS \"cellGeometry\"");
            AppendH3KRingReaggregateColumns(sb, h3Query);
            sb.Append(CultureInfo.InvariantCulture,
                $" FROM aggregated a, UNNEST(h3_grid_disk(a._h3cell, {kRingParam})) AS _k(neighbor) GROUP BY neighbor");
        }
        else
        {
            sb.Append(" ORDER BY COUNT(*) DESC");
        }

        if (h3Query.MaxCells is > 0)
        {
            var maxCellsParam = $"${paramIndex++}";
            parameters.Add(h3Query.MaxCells.Value);
            sb.Append(CultureInfo.InvariantCulture, $" LIMIT {maxCellsParam}");
        }

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public ParameterizedQuery BuildH3TileQuery(
        int layerId, int x, int y, int z, int resolution,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException("DuckDB provider does not support H3 tile generation.");
    }

    public ParameterizedQuery BuildClusterQuery(
        int layerId,
        FeatureQuery query,
        ClusterQuery clusterQuery,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException(
            "DuckDB provider does not support spatial clustering (ST_ClusterDBSCAN / ST_ClusterKMeans).");
    }

    public ParameterizedQuery BuildBufferAggregateQuery(
        int layerId,
        FeatureQuery query,
        BufferAggregateQuery bufferQuery,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException(
            "DuckDB provider does not support buffer-aggregate analytics (requires PostGIS ST_Buffer/ST_Union).");
    }

    public ParameterizedQuery BuildDensityQuery(
        int layerId,
        FeatureQuery query,
        DensityQuery densityQuery,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException(
            "DuckDB provider does not support density binning (requires PostGIS ST_HexagonGrid / ST_SquareGrid).");
    }

    public ParameterizedQuery BuildSpatialJoinQuery(
        int targetLayerId,
        FeatureQuery targetQuery,
        SpatialJoinQuery joinQuery,
        GeometryStorageType geometryStorageType = GeometryStorageType.Geometry)
    {
        throw new NotSupportedException(
            "DuckDB provider does not support spatial join analytics (requires PostGIS predicate pushdown).");
    }

    #region Private helpers

    private ParameterizedQuery BuildEncodedGeometrySelectQuery(
        int layerId, FeatureQuery query, string geometryFunction)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var columnsExpr = BuildAttributeColumnsExpression(mapping, query);
        var geomExpr = BuildTransformedGeometryExpression(mapping, query);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {mapping.QuotedObjectIdColumn}, {geometryFunction}({geomExpr}) AS geometry");

        if (!string.IsNullOrEmpty(columnsExpr))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {columnsExpr}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendOrderByClause(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private ParameterizedQuery BuildOptimizedEncodedSelectQuery(
        int layerId, FeatureQuery query, string geometryFunction)
    {
        GuardUnsupportedQueryFeatures(query);
        var mapping = _layerRegistry.GetRequiredMapping(layerId);
        var sb = new StringBuilder();
        var parameters = new List<object>();
        var paramIndex = 1;

        var columnsExpr = BuildAttributeColumnsExpression(mapping, query);
        var geomExpr = BuildTransformedGeometryExpression(mapping, query);

        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {mapping.QuotedObjectIdColumn}, {geometryFunction}({geomExpr}) AS geometry");

        if (!string.IsNullOrEmpty(columnsExpr))
        {
            sb.Append(CultureInfo.InvariantCulture, $", {columnsExpr}");
        }

        sb.Append(CultureInfo.InvariantCulture,
            $", COUNT(*) OVER() AS {DuckDBQueryEncoding.InternalTotalCountColumn}");
        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");

        AppendWhereClause(sb, mapping, query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, query, ref paramIndex, parameters);
        AppendOrderByClause(sb, mapping, query, ref paramIndex, parameters);
        AppendPagination(sb, query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private static string BuildTransformedGeometryExpression(DuckDBLayerMapping mapping, FeatureQuery query)
    {
        if (query.OutputSrid.HasValue && query.OutputSrid.Value != mapping.Srid)
        {
            return $"ST_Transform({mapping.QuotedGeometryColumn}, 'EPSG:{mapping.Srid}', 'EPSG:{query.OutputSrid.Value}', always_xy := true)";
        }

        return mapping.QuotedGeometryColumn;
    }

    private static string BuildGeometryWkbExpression(DuckDBLayerMapping mapping, FeatureQuery query)
    {
        var geomExpr = BuildTransformedGeometryExpression(mapping, query);
        return $"ST_AsWKB({geomExpr})";
    }

    private static string BuildAttributeColumnsExpression(DuckDBLayerMapping mapping, FeatureQuery query)
    {
        if (query.ExcludeAttributes)
        {
            return string.Empty;
        }

        // Null/default OutFields projects every column. An explicit empty array projects
        // none. IsEmpty throws on a default ImmutableArray, so test IsDefault first.
        IEnumerable<string> columns;
        if (!query.OutFields.HasValue || query.OutFields.Value.IsDefault)
        {
            columns = mapping.AttributeColumns;
        }
        else if (query.OutFields.Value.IsEmpty)
        {
            return string.Empty;
        }
        else
        {
            var requested = new HashSet<string>(query.OutFields.Value, StringComparer.OrdinalIgnoreCase);
            columns = mapping.AttributeColumns.Where(c => requested.Contains(c));
        }

        return string.Join(", ", columns.Select(DuckDBExternalSourceSql.QuoteAttribute));
    }

    private static void AppendWhereClause(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (query.TextSearch is { } search)
        {
            var searchIndex = paramIndex;
            var predicate = FeatureTextSearchSql.Build(search, field => { EnsureFieldIsConfigured(field, mapping); ValidateFieldName(field); return DuckDBExternalSourceSql.QuoteIdentifier(field); }, text =>
            {
                var marker = "$" + (searchIndex++).ToString(CultureInfo.InvariantCulture);
                parameters.Add(text);
                return marker;
            }, (column, value) => $"STRPOS({column}, {value})");
            paramIndex = searchIndex;
            sb.Append(" AND ").Append(predicate);
        }

        // Enforced row-visibility predicate (permanent filter + RLS) — applied first so it
        // cannot be overridden by caller-supplied filters.
        if (query.EnforcedSqlFilter != null)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" AND ({ConvertNamedParametersToPositional(query.EnforcedSqlFilter.Sql, ref paramIndex)})");
            foreach (var param in query.EnforcedSqlFilter.Parameters)
            {
                parameters.Add(param ?? DBNull.Value);
            }
        }

        if (query.SqlFilter != null)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" AND ({ConvertNamedParametersToPositional(query.SqlFilter.Sql, ref paramIndex)})");

            foreach (var param in query.SqlFilter.Parameters)
            {
                parameters.Add(param ?? DBNull.Value);
            }
        }
        else if (!string.IsNullOrWhiteSpace(query.Where))
        {
            var parameterizedClause = ParseAndParameterizeWhereClause(
                query.Where.Trim(), mapping, ref paramIndex, parameters);
            sb.Append(CultureInfo.InvariantCulture, $" AND ({parameterizedClause})");
        }

        if (query.ObjectIds.HasValue && !query.ObjectIds.Value.IsDefaultOrEmpty)
        {
            var objectIds = query.ObjectIds.Value;
            var placeholders = new string[objectIds.Length];
            for (var i = 0; i < objectIds.Length; i++)
            {
                placeholders[i] = $"${paramIndex++}";
                parameters.Add(objectIds[i]);
            }

            sb.Append(CultureInfo.InvariantCulture,
                $" AND {mapping.QuotedObjectIdColumn} IN ({string.Join(", ", placeholders)})");
        }

        AppendTemporalFilter(sb, mapping, query, ref paramIndex, parameters);
    }

    private static void AppendTemporalFilter(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (!query.TemporalFilter.HasValue)
        {
            return;
        }

        var filter = query.TemporalFilter.Value;
        if (!IsTemporalColumnAllowed(mapping, filter.PropertyName))
        {
            throw new ArgumentException(
                $"Invalid temporal field name: {filter.PropertyName}", nameof(query));
        }

        var startColumn = DuckDBExternalSourceSql.QuoteIdentifier(filter.PropertyName);

        // Interval-intersection semantics mirror the Postgres path
        // (docs/gis/temporal-animation-api.md): the row's interval is
        // [start, COALESCE(end, start)] and matches when it overlaps the
        // requested [filter.Start, filter.End] window. EndPropertyName is
        // populated by WMS/WMTS/MVT/OGC API Features when the layer
        // metadata declares an EndTimeField that resolves on the layer.
        string? endColumnExpr = null;
        if (!string.IsNullOrWhiteSpace(filter.EndPropertyName)
            && !filter.EndPropertyName.Equals(filter.PropertyName, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsTemporalColumnAllowed(mapping, filter.EndPropertyName))
            {
                throw new ArgumentException(
                    $"Invalid temporal field name: {filter.EndPropertyName}", nameof(query));
            }

            var endCol = DuckDBExternalSourceSql.QuoteIdentifier(filter.EndPropertyName);
            endColumnExpr = $"COALESCE({endCol}, {startColumn})";
        }

        string? predicate = null;
        if (filter.Start.HasValue && filter.End.HasValue)
        {
            var startIndex = paramIndex++;
            var endIndex = paramIndex++;
            // DateTimeOffset.UtcDateTime yields Kind=Unspecified; DuckDB.NET binds an
            // Unspecified DateTime as a naive TIMESTAMP that shifts the window when the
            // DuckDB session timezone is non-UTC. Force UTC kind so it binds as TIMESTAMPTZ.
            parameters.Add(DateTime.SpecifyKind(filter.Start.Value.UtcDateTime, DateTimeKind.Utc));
            parameters.Add(DateTime.SpecifyKind(filter.End.Value.UtcDateTime, DateTimeKind.Utc));

            var startCast = TemporalParameterCast(filter.PropertyType);
            var rowEnd = endColumnExpr ?? startColumn;
            predicate = $"{rowEnd} >= ${startIndex}{startCast} AND {startColumn} <= ${endIndex}{startCast}";
        }
        else if (filter.Start.HasValue)
        {
            var startIndex = paramIndex++;
            parameters.Add(DateTime.SpecifyKind(filter.Start.Value.UtcDateTime, DateTimeKind.Utc));
            var startCast = TemporalParameterCast(filter.PropertyType);
            var rowEnd = endColumnExpr ?? startColumn;
            predicate = $"{rowEnd} >= ${startIndex}{startCast}";
        }
        else if (filter.End.HasValue)
        {
            var endIndex = paramIndex++;
            parameters.Add(DateTime.SpecifyKind(filter.End.Value.UtcDateTime, DateTimeKind.Utc));
            var endCast = TemporalParameterCast(filter.PropertyType);
            predicate = $"{startColumn} <= ${endIndex}{endCast}";
        }

        if (predicate is null)
        {
            return;
        }

        sb.Append(CultureInfo.InvariantCulture, $" AND {predicate}");
    }

    private static bool IsTemporalColumnAllowed(DuckDBLayerMapping mapping, string columnName)
    {
        return mapping.AttributeColumns.Any(attribute => attribute.Equals(columnName, StringComparison.OrdinalIgnoreCase));
    }

    // The bound parameter is a naive DateTime carrying UTC wall-clock components
    // (filter.Start/End .UtcDateTime, Kind=Unspecified). DuckDB.NET binds it as a
    // naive TIMESTAMP, and casting a naive TIMESTAMP straight to TIMESTAMPTZ would
    // reinterpret those components in the session TimeZone — shifting the [start, end]
    // window by the session offset on non-UTC sessions. "::TIMESTAMP AT TIME ZONE 'UTC'"
    // pins the interpretation to UTC, producing a TIMESTAMPTZ that compares correctly
    // against the TIMESTAMPTZ column regardless of session zone (mirrors the Postgres
    // timestamptz path). DATE has no zone, so it is bound directly.
    private static string TemporalParameterCast(TemporalPropertyType propertyType)
        => propertyType == TemporalPropertyType.Date ? "::DATE" : "::TIMESTAMP AT TIME ZONE 'UTC'";

    private static void AppendSpatialFilter(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (!query.SpatialFilter.HasValue)
        {
            return;
        }

        var filter = query.SpatialFilter.Value;
        var geomCol = mapping.QuotedGeometryColumn;
        var pushedBbox = TryAppendBboxCoveringFilter(sb, mapping, filter, ref paramIndex, parameters);
        if (pushedBbox && filter.SpatialRelationship == SpatialRelationship.EnvelopeIntersects && filter.AllowEnvelopeOnly)
        {
            return;
        }

        var filterGeomParam = BuildFilterGeometryExpression(filter, mapping, ref paramIndex, parameters);

        var clause = filter.SpatialRelationship switch
        {
            SpatialRelationship.Intersects =>
                $"ST_Intersects({geomCol}, {filterGeomParam})",
            // GSR semantics: esriSpatialRelWithin = filter geometry is within feature geometry;
            // esriSpatialRelContains = filter geometry contains feature geometry. Lead with the
            // filter geometry to match the canonical PostGIS reference. Reversing the
            // operands inverts the relationship (ST_Within(A,B) == ST_Contains(B,A)) and returns
            // the wrong (typically empty) result set.
            SpatialRelationship.Within =>
                $"ST_Within({filterGeomParam}, {geomCol})",
            SpatialRelationship.Contains =>
                $"ST_Contains({filterGeomParam}, {geomCol})",
            SpatialRelationship.EnvelopeIntersects =>
                $"ST_Intersects(ST_Envelope({geomCol}), ST_Envelope({filterGeomParam}))",
            SpatialRelationship.Crosses =>
                $"ST_Crosses({geomCol}, {filterGeomParam})",
            SpatialRelationship.Touches =>
                $"ST_Touches({geomCol}, {filterGeomParam})",
            SpatialRelationship.Overlaps =>
                $"ST_Overlaps({geomCol}, {filterGeomParam})",
            SpatialRelationship.Disjoint =>
                $"ST_Disjoint({geomCol}, {filterGeomParam})",
            SpatialRelationship.Equals =>
                $"ST_Equals({geomCol}, {filterGeomParam})",
            SpatialRelationship.WithinDistance when filter.Distance.HasValue =>
                BuildWithinDistanceClause(geomCol, filterGeomParam, filter, mapping, ref paramIndex, parameters),
            _ => throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the DuckDB provider.")
        };

        sb.Append(CultureInfo.InvariantCulture, $" AND {clause}");
    }

    private static void AppendOrderByClause(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var clauses = new List<string>();
        foreach (var orderBy in query.OrderBy.Value)
        {
            if (!FeatureFieldNameSyntax.IsValid(orderBy.Field))
            {
                throw new ArgumentException($"Invalid order-by field name: {orderBy.Field}");
            }

            var resolved = ResolveDeclaredField(orderBy.Field, mapping, "ORDER BY");
            var direction = orderBy.Ascending ? "ASC" : "DESC";
            clauses.Add($"{DuckDBExternalSourceSql.QuoteIdentifier(resolved)} {direction}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", clauses)}");
    }

    private static void AppendPagination(
        StringBuilder sb,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (query.Limit.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" LIMIT ${paramIndex++}");
            parameters.Add(Math.Max(0, query.Limit.Value));
        }

        if (query.Offset.HasValue && query.Offset.Value > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" OFFSET ${paramIndex++}");
            parameters.Add(query.Offset.Value);
        }
    }

    private static string BuildStatisticColumns(
        DuckDBLayerMapping mapping,
        System.Collections.Immutable.ImmutableArray<StatisticDefinition>? statistics)
    {
        if (!statistics.HasValue || statistics.Value.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        var columns = new List<string>();
        foreach (var stat in statistics.Value)
        {
            ValidateFieldName(stat.OnStatisticField);
            ValidateOutputAlias(stat.OutStatisticFieldName);
            var resolved = ResolveDeclaredField(stat.OnStatisticField, mapping, "OutStatistics");
            var fieldExpr = DuckDBExternalSourceSql.QuoteIdentifier(resolved);
            var alias = DuckDBExternalSourceSql.QuoteIdentifier(stat.OutStatisticFieldName);
            var statExpr = FormatStatisticExpression(stat.StatisticType, fieldExpr);
            columns.Add($"{statExpr} AS {alias}");
        }

        return string.Join(", ", columns);
    }

    private static string FormatStatisticExpression(StatisticType statisticType, string fieldExpr)
        => statisticType switch
        {
            StatisticType.Count => $"COUNT({fieldExpr})",
            StatisticType.Sum => $"SUM({fieldExpr})",
            StatisticType.Min => $"MIN({fieldExpr})",
            StatisticType.Max => $"MAX({fieldExpr})",
            StatisticType.Avg => $"AVG({fieldExpr})",
            StatisticType.Stddev => $"STDDEV({fieldExpr})",
            StatisticType.Var => $"VAR_SAMP({fieldExpr})",
            _ => throw new NotSupportedException($"Unsupported statistic type: {statisticType}")
        };

    private static string FormatHavingOperator(HavingComparisonOperator op)
        => op switch
        {
            HavingComparisonOperator.Equal => "=",
            HavingComparisonOperator.NotEqual => "<>",
            HavingComparisonOperator.GreaterThan => ">",
            HavingComparisonOperator.GreaterThanOrEqual => ">=",
            HavingComparisonOperator.LessThan => "<",
            HavingComparisonOperator.LessThanOrEqual => "<=",
            _ => throw new NotSupportedException(
                $"Having operator '{op}' is not supported by the DuckDB provider.")
        };

    private static void GuardUnsupportedQueryFeatures(FeatureQuery query)
    {
        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the DuckDB provider in this slice. " +
                "Query the default version or use a PostGIS-backed layer.");
        }

        if (query.Distinct)
        {
            throw new NotSupportedException(
                "Distinct queries are not supported by the DuckDB provider in this slice. " +
                "Apply distinct deduplication in the calling layer or use a PostGIS-backed layer.");
        }
    }

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldNameRegex();

    private static void ValidateFieldName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName) || !FieldNameRegex().IsMatch(fieldName))
        {
            throw new ArgumentException($"Invalid field name: {fieldName}");
        }
    }

    // Output aliases are always emitted through QuoteIdentifier, so any Unicode identifier
    // within the 63-byte limit is a valid result column name (same rule as PostgreSQL).
    private static void ValidateOutputAlias(string alias)
    {
        if (!SqlIdentifier.IsUnicodeIdentifier(alias))
        {
            throw new ArgumentException($"Invalid output statistic field name: {alias}");
        }
    }

    private static string ResolveDeclaredField(string fieldName, DuckDBLayerMapping mapping, string clause)
        => RelationalFeatureStoreHelpers.ResolveDeclaredField(
            new DeclaredFieldScope
            {
                LayerId = mapping.LayerId,
                PrimaryKeyColumn = mapping.ObjectIdColumn,
                GeometryColumn = mapping.GeometryColumn,
                AttributeColumns = mapping.AttributeColumns,
            },
            fieldName,
            clause);

    private static void EnsureFieldIsConfigured(string fieldName, DuckDBLayerMapping mapping)
    {
        if (!mapping.AttributeColumns.Contains(fieldName, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Field '{fieldName}' is not defined on layer {mapping.LayerId}.");
        }
    }

    private static string ValidateCalendarUnit(string unit) =>
        unit.ToLowerInvariant() switch
        {
            "year" => "year",
            "quarter" => "quarter",
            "month" => "month",
            "week" => "week",
            "day" => "day",
            "hour" => "hour",
            "minute" => "minute",
            "second" => "second",
            "millisecond" => "millisecond",
            "microsecond" => "microsecond",
            _ => throw new ArgumentException($"Unsupported calendar unit: {unit}")
        };

    private static string ConvertNamedParametersToPositional(string sql, ref int paramIndex)
    {
        // DuckDB's native translator emits 1-based $N placeholders. Rebase them to the
        // builder's current position so enforced filters, caller filters, object IDs, and
        // temporal predicates cannot reuse the same parameter slots. Scan outside quoted
        // literals and identifiers so tokens such as 'cost is $100' or "col@p0" stay intact.
        sql = RebaseParameterTokens(sql, ParameterSyntax.Positional, ref paramIndex);

        // Collect unique @pN indices in ascending order and map densely so sparse filters
        // (@p0, @p3 with only 2 entries) do not advance paramIndex past the bound count.
        return RebaseParameterTokens(sql, ParameterSyntax.Named, ref paramIndex);
    }

    private enum ParameterSyntax
    {
        Positional,
        Named,
    }

    private readonly record struct ParameterToken(int Number, int EndIndex);

    private static string RebaseParameterTokens(string sql, ParameterSyntax syntax, ref int paramIndex)
    {
        var sortedIndices = CollectParameterIndices(sql, syntax);
        if (sortedIndices.Count == 0)
        {
            return sql;
        }

        var current = paramIndex;
        var indexMap = new Dictionary<int, int>(sortedIndices.Count);
        var rank = 0;
        foreach (var sourceIndex in sortedIndices)
        {
            indexMap[sourceIndex] = current + rank++;
        }

        paramIndex = current + sortedIndices.Count;
        return RewriteParameterTokens(sql, syntax, indexMap);
    }

    private static SortedSet<int> CollectParameterIndices(string sql, ParameterSyntax syntax)
    {
        var sortedIndices = new SortedSet<int>();
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i);
            if (skippedEnd >= 0)
            {
                i = skippedEnd;
                continue;
            }

            if (TryParseParameterToken(sql, i, syntax) is { } token)
            {
                sortedIndices.Add(token.Number);
                i = token.EndIndex - 1;
            }
        }

        return sortedIndices;
    }

    private static string RewriteParameterTokens(string sql, ParameterSyntax syntax, Dictionary<int, int> indexMap)
    {
        var sb = new StringBuilder(sql.Length + 16);
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i);
            if (skippedEnd >= 0)
            {
                sb.Append(sql, i, skippedEnd - i + 1);
                i = skippedEnd;
                continue;
            }

            if (TryParseParameterToken(sql, i, syntax) is { } token && indexMap.TryGetValue(token.Number, out var mapped))
            {
                sb.Append('$').Append(mapped.ToString(CultureInfo.InvariantCulture));
                i = token.EndIndex - 1;
                continue;
            }

            sb.Append(sql[i]);
        }

        return sb.ToString();
    }

    private static int SkipQuotedToken(string sql, int start)
    {
        var quote = sql[start];
        if (quote is not ('"' or '\''))
        {
            return -1;
        }

        for (var index = start + 1; index < sql.Length; index++)
        {
            if (sql[index] != quote)
            {
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == quote)
            {
                index++;
                continue;
            }

            return index;
        }

        return sql.Length - 1;
    }

    private static ParameterToken? TryParseParameterToken(string sql, int start, ParameterSyntax syntax)
    {
        var digitStart = GetParameterDigitStart(sql, start, syntax);
        if (digitStart < 0)
        {
            return null;
        }

        var cursor = digitStart;
        while (cursor < sql.Length && char.IsAsciiDigit(sql[cursor]))
        {
            cursor++;
        }

        if (cursor < sql.Length && (char.IsLetterOrDigit(sql[cursor]) || sql[cursor] == '_'))
        {
            return null;
        }

        return int.TryParse(sql.AsSpan(digitStart, cursor - digitStart), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new ParameterToken(number, cursor)
            : null;
    }

    private static int GetParameterDigitStart(string sql, int start, ParameterSyntax syntax)
    {
        if (syntax == ParameterSyntax.Positional)
        {
            return sql[start] == '$' && start + 1 < sql.Length && char.IsAsciiDigit(sql[start + 1])
                ? start + 1
                : -1;
        }

        return sql[start] == '@' && start + 2 < sql.Length && sql[start + 1] == 'p' && char.IsAsciiDigit(sql[start + 2])
            ? start + 2
            : -1;
    }

    private static string ParseAndParameterizeWhereClause(
        string whereClause,
        DuckDBLayerMapping mapping,
        ref int paramIndex,
        List<object> parameters)
    {
        // Use direct column references for DuckDB (no JSONB path expressions)
        // Delegate to shared WHERE parsing with DuckDB column mapping
        var parameterizedExpressions = new List<string>();
        foreach (var expression in LegacyWhereClauseParser.Parse(WhereClauseSplitter.SplitOnAnd(whereClause), LegacyWhereGrammar.Basic))
        {
            if (expression.Kind == LegacyWhereExpressionKind.True)
            {
                parameterizedExpressions.Add("TRUE");
                continue;
            }

            var nullMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.NullCheck)
            {
                var field = nullMatch.Groups["field"].Value;
                ValidateFieldName(field);
                EnsureFieldIsConfigured(field, mapping);
                var notToken = nullMatch.Groups["not"].Value;
                var notClause = string.IsNullOrWhiteSpace(notToken) ? string.Empty : "NOT ";
                parameterizedExpressions.Add($"{DuckDBExternalSourceSql.QuoteIdentifier(field)} IS {notClause}NULL");
                continue;
            }

            // Comparison pattern: field op value
            var compMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.Comparison)
            {
                var field = compMatch.Groups["field"].Value;
                ValidateFieldName(field);
                EnsureFieldIsConfigured(field, mapping);
                var op = LegacyWhereClauseParser.NormalizeOperator(compMatch.Groups["op"].Value, LegacyWhereGrammar.Basic);
                var valueToken = compMatch.Groups["value"].Value;
                var value = LegacyWhereClauseParser.ParseValueToken(valueToken);

                parameterizedExpressions.Add($"{DuckDBExternalSourceSql.QuoteIdentifier(field)} {op} ${paramIndex++}");
                parameters.Add(value);
                continue;
            }

            throw new ArgumentException("WHERE clause format not supported.");
        }

        return string.Join(" AND ", parameterizedExpressions);
    }

    private static string BuildFilterGeometryExpression(
        SpatialFilter filter,
        DuckDBLayerMapping mapping,
        ref int paramIndex,
        List<object> parameters)
    {
        var baseGeometry = $"ST_GeomFromWKB(${paramIndex++})";
        parameters.Add(filter.Geometry);

        if (filter.Srid.HasValue && filter.Srid.Value > 0 && filter.Srid.Value != mapping.Srid)
        {
            // always_xy := true keeps DuckDB in X=lon/Y=lat order to match Honua's canonical WKB
            // contract; without it DuckDB applies the authority axis order (lat/lon for EPSG:4326)
            // and the transformed filter geometry would be transposed relative to the stored column.
            return $"ST_Transform({baseGeometry}, 'EPSG:{filter.Srid.Value}', 'EPSG:{mapping.Srid}', always_xy := true)";
        }

        return baseGeometry;
    }

    private static string BuildWithinDistanceClause(
        string geomCol, string filterGeomParam,
        SpatialFilter filter, DuckDBLayerMapping mapping,
        ref int paramIndex, List<object> parameters)
    {
        var distanceInMeters = ConvertDistanceToMeters(filter.Distance!.Value, filter.DistanceUnit);

        // DuckDB ST_DWithin operates in the CRS's native units. Distance filters carry the client
        // distance in meters, so the branch selection has to match the storage CRS's unit:
        //   * Known geographic (degree) CRSs  -> ST_Distance_Spheroid (geodesic, metres).
        //   * Projected metre-unit CRSs       -> planar ST_DWithin with the metre distance.
        //   * Plausibly-geographic-but-unlisted CRSs (EPSG 4000-4999 outside the allowlist)
        //     -> reject, because running planar ST_DWithin would compare metres to degrees and
        //        match the entire planet. See distance policy note below.
        if (mapping.Srid == DuckDbGeodesicSql.Nad27Srid)
        {
            // NAD27 degrees are not WGS 84. The spatial extension's ST_Transform applies the
            // datum shift to EPSG:4326; measuring the original degrees on the spheroid would skip it.
            parameters.Add(distanceInMeters);
            return $"{DuckDbGeodesicSql.Nad27SpheroidDistance(geomCol, filterGeomParam)} <= ${paramIndex++}";
        }

        if (IsGeographicSrid(mapping.Srid))
        {
            parameters.Add(distanceInMeters);

            // Axis contract: DuckDB's *_Spheroid functions document their inputs as EPSG:4326 in
            // latitude/longitude order, but Honua stores coordinates X=longitude, Y=latitude.
            // ST_FlipCoordinates swaps to the lat/lon order the spheroid model expects so the
            // geodesic distance is computed on the correct axes.
            return $"ST_Distance_Spheroid(ST_FlipCoordinates({geomCol}), ST_FlipCoordinates({filterGeomParam})) <= ${paramIndex++}";
        }

        // Safety net: the geodesic-safe allowlist
        // (GeographicSridClassifier.GeodesicDistanceSafeSrids, surfaced via
        // DistanceConversions.IsGeographicSrid) only covers the well-known WGS 84-spheroid-safe
        // codes. Any other SRID in
        // the EPSG geographic 2D range (4000-4999) is almost certainly a lat/lon degree CRS
        // (e.g. 4674 SIRGAS 2000, 4490 CGCS2000, 4230 ED50) whose geodesy we cannot establish from
        // the static list. Running planar ST_DWithin(metres) against degrees would silently match
        // the whole planet, so reject distance filters on those SRIDs rather than return wrong
        // results. Projected metre-unit CRSs (outside 4000-4999) keep the correct planar path.
        if (IsUnlistedGeographicSridRange(mapping.Srid))
        {
            throw new NotSupportedException(
                $"Distance spatial filters are not supported for layer SRID {mapping.Srid} in the DuckDB provider. " +
                $"This SRID falls in the EPSG geographic range (4000-4999) but is not in the geodesic allowlist, " +
                $"so its distance semantics cannot be established without projecting. " +
                $"Pre-project the layer to EPSG:4326 or a projected metre-unit CRS before issuing distance filters.");
        }

        // Projected CRS: planar ST_DWithin in the layer's native linear units.
        var distanceInCrsUnits = distanceInMeters / Honua.Core.Features.Infrastructure.Crs.CrsLinearUnitFactor.LinearUnitToMeters(mapping.Srid);
        parameters.Add(distanceInCrsUnits);
        return $"ST_DWithin({geomCol}, {filterGeomParam}, ${paramIndex++})";
    }

    private static bool TryAppendBboxCoveringFilter(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        SpatialFilter filter,
        ref int paramIndex,
        List<object> parameters)
    {
        if (mapping.QuotedBboxColumn is null
            || filter.GetBboxCoveringBounds(mapping.Srid) is not { } bounds)
        {
            return false;
        }

        var bboxCol = mapping.QuotedBboxColumn;
        var minXParam = $"${paramIndex++}";
        var maxXParam = $"${paramIndex++}";
        var minYParam = $"${paramIndex++}";
        var maxYParam = $"${paramIndex++}";
        parameters.Add(bounds.MinX);
        parameters.Add(bounds.MaxX);
        parameters.Add(bounds.MinY);
        parameters.Add(bounds.MaxY);

        sb.Append(CultureInfo.InvariantCulture,
            $" AND {bboxCol}.xmax >= {minXParam} AND {bboxCol}.xmin <= {maxXParam} AND {bboxCol}.ymax >= {minYParam} AND {bboxCol}.ymin <= {maxYParam}");
        return true;
    }

    private static void AppendH3StatisticsColumns(
        StringBuilder sb,
        DuckDBLayerMapping mapping,
        H3AggregationQuery h3Query)
    {
        if (h3Query.OutStatistics is { IsDefaultOrEmpty: false } stats)
        {
            var statsSql = BuildStatisticColumns(mapping, stats);
            sb.Append(CultureInfo.InvariantCulture, $", {statsSql}");
            return;
        }

        sb.Append(CultureInfo.InvariantCulture, $", COUNT({mapping.QuotedObjectIdColumn}) AS \"count\"");
    }

    private static void AppendH3KRingReaggregateColumns(StringBuilder sb, H3AggregationQuery h3Query)
    {
        if (h3Query.OutStatistics is not { IsDefaultOrEmpty: false } stats)
        {
            sb.Append(", SUM(a.\"count\") AS \"count\"");
            return;
        }

        foreach (var stat in stats)
        {
            ValidateOutputAlias(stat.OutStatisticFieldName);
            var alias = DuckDBExternalSourceSql.QuoteIdentifier(stat.OutStatisticFieldName);
            var agg = stat.StatisticType switch
            {
                StatisticType.Count or StatisticType.Sum => $"SUM(a.{alias})",
                StatisticType.Min => $"MIN(a.{alias})",
                StatisticType.Max => $"MAX(a.{alias})",
                _ => $"AVG(a.{alias})",
            };
            sb.Append(CultureInfo.InvariantCulture, $", {agg} AS {alias}");
        }
    }

    private static bool IsUnlistedGeographicSridRange(int srid)
        => srid is >= 4000 and <= 4999 && !IsGeographicSrid(srid);

    private static bool IsGeographicSrid(int srid) => DistanceConversions.IsGeographicSrid(srid);

    private static double ConvertDistanceToMeters(double distance, DistanceUnit unit) =>
        DistanceConversions.ToMeters(distance, unit);

    #endregion
}
