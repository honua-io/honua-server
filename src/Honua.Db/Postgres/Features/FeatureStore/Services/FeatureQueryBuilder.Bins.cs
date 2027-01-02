// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    public CoreParameterizedQuery BuildBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition binDefinition,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "bins");
        if (!IsValidFieldName(binDefinition.Field))
        {
            throw new ArgumentException($"Invalid bin field name: {binDefinition.Field}", nameof(binDefinition));
        }

        return binDefinition.Type switch
        {
            BinType.FixedInterval => BuildFixedIntervalBinsQuery(layerId, query, binDefinition, geometryStorageType),
            BinType.AutoInterval => BuildAutoIntervalBinsQuery(layerId, query, binDefinition, geometryStorageType),
            BinType.FixedBoundaries => BuildFixedBoundariesBinsQuery(layerId, query, binDefinition, geometryStorageType),
            BinType.Date => BuildDateTypeBinsQuery(layerId, query, binDefinition, geometryStorageType),
            BinType.Classification => BuildClassificationBinsQuery(layerId, query, binDefinition, geometryStorageType),
            _ => throw new ArgumentOutOfRangeException(nameof(binDefinition), binDefinition.Type, "Unsupported bin type")
        };
    }

    private static string BuildNullableBinNumericExpression(string fieldExpr)
        => $"NULLIF(({fieldExpr})::text, '')::numeric";

    private readonly record struct FixedIntervalSpec
    {
        public required double Start { get; init; }
        public double? End { get; init; }
        public required double IntervalSize { get; init; }
        public long? LastBucketIndex { get; init; }
    }

    private static FixedIntervalSpec ValidateFixedIntervalBin(BinDefinition bin)
    {
        var start = bin.IntervalStart ?? 0;
        var intervalSize = bin.IntervalSize ?? 1;
        if (!double.IsFinite(start))
        {
            throw new ArgumentOutOfRangeException(nameof(bin), start, "Interval start must be a finite number.");
        }

        if (!double.IsFinite(intervalSize) || intervalSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bin), intervalSize, "Interval size must be a finite positive number.");
        }

        if (bin.IntervalEnd is not { } end)
        {
            return new FixedIntervalSpec { Start = start, IntervalSize = intervalSize };
        }

        if (!double.IsFinite(end))
        {
            throw new ArgumentOutOfRangeException(nameof(bin), end, "Interval end must be a finite number.");
        }

        if (end <= start)
        {
            throw new ArgumentOutOfRangeException(nameof(bin), end, "Interval end must be greater than interval start.");
        }

        var rawBuckets = Math.Ceiling((end - start) / intervalSize);
        if (!double.IsFinite(rawBuckets) || rawBuckets > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(bin), intervalSize, "Interval range produces too many buckets.");
        }

        return new FixedIntervalSpec { Start = start, End = end, IntervalSize = intervalSize, LastBucketIndex = Math.Max(0, (long)rawBuckets - 1) };
    }

    private static (string StartLiteral, string SizeLiteral, string BucketExpr) BuildFixedIntervalBucketExpression(
        string numericExpr,
        FixedIntervalSpec spec)
    {
        var startLiteral = spec.Start.ToString("R", CultureInfo.InvariantCulture);
        var sizeLiteral = spec.IntervalSize.ToString("R", CultureInfo.InvariantCulture);
        var rawBucketExpr = $"FLOOR(({numericExpr} - ({startLiteral})::numeric) / ({sizeLiteral})::numeric)::bigint";
        var bucketExpr = spec.LastBucketIndex is { } maxBucket
            ? $"LEAST({rawBucketExpr}, {maxBucket.ToString(CultureInfo.InvariantCulture)})"
            : rawBucketExpr;
        return (startLiteral, sizeLiteral, bucketExpr);
    }

    private CoreParameterizedQuery BuildFixedIntervalBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition bin,
        CoreGeometryStorageType geometryStorageType)
    {
        var spec = ValidateFixedIntervalBin(bin);
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var numericExpr = BuildNullableBinNumericExpression(GetFieldExpression(bin.Field));
            var (startLiteral, sizeLiteral, bucketExpr) = BuildFixedIntervalBucketExpression(numericExpr, spec);

            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT (({startLiteral})::numeric + ({bucketExpr}) * ({sizeLiteral})::numeric) AS \"lowerBoundary\"");
            sql.Append(CultureInfo.InvariantCulture,
                $", (({startLiteral})::numeric + (({bucketExpr}) + 1) * ({sizeLiteral})::numeric) AS \"upperBoundary\"");
            AppendBinStatisticsColumns(sql, bin);
            sql.Append(CultureInfo.InvariantCulture, $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendFixedIntervalBoundsCondition(sql, numericExpr, (startLiteral, spec));
            AppendBinFiltersAndFooter(sql, query, new BinFooterContext { GeometryStorageType = geometryStorageType, BucketExpr = bucketExpr, ParamIndex = paramIndex, Parameters = parameters });
            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void AppendFixedIntervalBoundsCondition(
        StringBuilder sql,
        string numericExpr,
        (string StartLiteral, FixedIntervalSpec Spec) bounds)
    {
        if (bounds.Spec.End is { } endValue)
        {
            sql.Append(CultureInfo.InvariantCulture,
                $" AND {numericExpr} >= ({bounds.StartLiteral})::numeric AND {numericExpr} <= ({endValue.ToString("R", CultureInfo.InvariantCulture)})::numeric");
            return;
        }

        sql.Append(CultureInfo.InvariantCulture, $" AND {numericExpr} IS NOT NULL");
    }

    private readonly record struct BinFooterContext
    {
        public required CoreGeometryStorageType GeometryStorageType { get; init; }
        public required string BucketExpr { get; init; }
        public required int ParamIndex { get; init; }
        public required List<object> Parameters { get; init; }
    }

    private void AppendBinFiltersAndFooter(StringBuilder sql, FeatureQuery query, BinFooterContext context)
    {
        var paramIndex = context.ParamIndex;
        AppendWhereClause(sql, query, ref paramIndex, context.Parameters);
        AppendTemporalFilter(sql, query, ref paramIndex, context.Parameters);
        AppendSpatialFilter(sql, query, context.GeometryStorageType, ref paramIndex, context.Parameters);
        sql.Append(CultureInfo.InvariantCulture, $" GROUP BY {context.BucketExpr} ORDER BY {context.BucketExpr}");
        AppendBinLimit(sql, query);
    }

    private CoreParameterizedQuery BuildAutoIntervalBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition bin,
        CoreGeometryStorageType geometryStorageType)
    {
        var numBins = bin.NumBins ?? 10;
        if (numBins <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bin), numBins, "Number of bins must be greater than zero.");
        }

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var fieldExpr = GetFieldExpression(bin.Field);
            var numericExpr = BuildNullableBinNumericExpression(fieldExpr);

            // CTE to compute min/max, then width_bucket
            sql.Append("WITH range AS (");
            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT MIN({numericExpr}) AS min_val, MAX({numericExpr}) AS max_val");
            sql.Append(CultureInfo.InvariantCulture,
                $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            // Mirror ALL outer-query filters (attribute, temporal, spatial) so the
            // bucket range is derived from the same row set that gets binned;
            // otherwise a filtered request computes boundaries spanning the whole
            // layer and produces skewed/empty buckets.
            var cteParamIndex = paramIndex;
            var cteParameters = new List<object>();
            AppendWhereClause(sql, query, ref cteParamIndex, cteParameters);
            AppendTemporalFilter(sql, query, ref cteParamIndex, cteParameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref cteParamIndex, cteParameters);

            sql.Append(") SELECT ");
            sql.Append(CultureInfo.InvariantCulture,
                $"(range.min_val + (width_bucket({numericExpr}, range.min_val, range.max_val + 0.0001, {numBins}) - 1) * ((range.max_val - range.min_val) / {numBins}))::numeric AS \"lowerBoundary\"");
            sql.Append(CultureInfo.InvariantCulture,
                $", (range.min_val + width_bucket({numericExpr}, range.min_val, range.max_val + 0.0001, {numBins}) * ((range.max_val - range.min_val) / {numBins}))::numeric AS \"upperBoundary\"");

            AppendBinStatisticsColumns(sql, bin);

            sql.Append(CultureInfo.InvariantCulture,
                $" FROM {_tableName}, range WHERE {DatabaseSchema.LayerIdColumn} = $1 AND {numericExpr} IS NOT NULL");

            // Reuse CTE parameters
            parameters.AddRange(cteParameters);
            paramIndex = cteParamIndex;
            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture,
                $" GROUP BY width_bucket({numericExpr}, range.min_val, range.max_val + 0.0001, {numBins}), range.min_val, range.max_val");
            sql.Append(CultureInfo.InvariantCulture,
                $" ORDER BY width_bucket({numericExpr}, range.min_val, range.max_val + 0.0001, {numBins})");
            AppendBinLimit(sql, query);
            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void ValidateFixedBoundaries(BinDefinition bin)
    {
        if (!bin.Boundaries.HasValue || bin.Boundaries.Value.IsDefault || bin.Boundaries.Value.Length < 2)
        {
            throw new ArgumentException("Fixed boundaries require at least two boundary values.", nameof(bin));
        }

        var boundaries = bin.Boundaries.Value;
        for (var i = 0; i < boundaries.Length; i++)
        {
            if (!double.IsFinite(boundaries[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(bin), boundaries[i], "Bin boundary values must be finite numbers.");
            }

            if (i > 0 && boundaries[i] <= boundaries[i - 1])
            {
                throw new ArgumentException("Bin boundary values must be strictly increasing.", nameof(bin));
            }
        }
    }

    private static string SqlBoundary(double boundary) => boundary.ToString(CultureInfo.InvariantCulture);

    private static string FixedBoundaryCondition(string numericExpr, BinDefinition bin, int binIndex)
    {
        var boundaries = bin.Boundaries!.Value;
        var isLast = binIndex == boundaries.Length - 2;
        var conditions = new List<string>();
        if (binIndex > 0 || !bin.OuterBinsAreOpen)
        {
            conditions.Add($"{numericExpr} >= {SqlBoundary(boundaries[binIndex])}");
        }

        if (!isLast || !bin.OuterBinsAreOpen)
        {
            conditions.Add($"{numericExpr} {(isLast ? "<=" : "<")} {SqlBoundary(boundaries[binIndex + 1])}");
        }

        return conditions.Count == 0 ? $"{numericExpr} IS NOT NULL" : string.Join(" AND ", conditions);
    }

    private static string FixedBoundaryRange(string numericExpr, BinDefinition bin)
        => bin.OuterBinsAreOpen
            ? $"{numericExpr} NOT IN ('NaN', 'Infinity', '-Infinity')"
            : $"{numericExpr} >= {SqlBoundary(bin.Boundaries!.Value[0])} AND {numericExpr} <= {SqlBoundary(bin.Boundaries!.Value[^1])}";

    private static void AppendFixedBoundaryCases(StringBuilder sql, string numericExpr, BinDefinition bin)
    {
        var boundaries = bin.Boundaries!.Value;
        var conditions = Enumerable.Range(0, boundaries.Length - 1)
            .Select(binIndex => FixedBoundaryCondition(numericExpr, bin, binIndex))
            .ToArray();

        sql.Append("SELECT ");
        AppendBinCase(sql, conditions, static binIndex => binIndex.ToString(CultureInfo.InvariantCulture));
        sql.Append(" AS bin_idx, ");
        AppendBinCase(sql, conditions, binIndex => $"{SqlBoundary(boundaries[binIndex])}::double precision");
        sql.Append(" AS \"lowerBoundary\", ");
        AppendBinCase(sql, conditions, binIndex => $"{SqlBoundary(boundaries[binIndex + 1])}::double precision");
        sql.Append(" AS \"upperBoundary\"");
    }

    private static void AppendBinCase(StringBuilder sql, string[] conditions, Func<int, string> valueForBin)
    {
        sql.Append("CASE ");
        for (var binIndex = 0; binIndex < conditions.Length; binIndex++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"WHEN {conditions[binIndex]} THEN {valueForBin(binIndex)} ");
        }

        sql.Append("END");
    }

    private CoreParameterizedQuery BuildFixedBoundariesBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition bin,
        CoreGeometryStorageType geometryStorageType)
    {
        ValidateFixedBoundaries(bin);

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var fieldExpr = GetFieldExpression(bin.Field);
            var numericExpr = BuildNullableBinNumericExpression(fieldExpr);

            AppendFixedBoundaryCases(sql, numericExpr, bin);
            AppendBinStatisticsColumns(sql, bin);

            sql.Append(CultureInfo.InvariantCulture,
                $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture, $" AND {FixedBoundaryRange(numericExpr, bin)}");

            sql.Append(" GROUP BY bin_idx, \"lowerBoundary\", \"upperBoundary\"");
            sql.Append(" ORDER BY bin_idx");
            AppendBinLimit(sql, query);
            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private CoreParameterizedQuery BuildDateTypeBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition bin,
        CoreGeometryStorageType geometryStorageType)
    {
        if (!bin.DateBin.HasValue)
        {
            throw new ArgumentException("DateBin must be specified for date-type binning.", nameof(bin));
        }

        return BuildDateBinsQuery(
            layerId, query, bin.DateBin.Value with { OutStatistics = bin.OutStatistics }, geometryStorageType);
    }

    private CoreParameterizedQuery BuildClassificationBinsQuery(
        int layerId,
        FeatureQuery query,
        BinDefinition bin,
        CoreGeometryStorageType geometryStorageType)
    {
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var fieldExpr = GetFieldExpression(bin.Field);

            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT {fieldExpr} AS {SanitizeAlias(bin.Field)}");

            AppendBinStatisticsColumns(sql, bin);

            sql.Append(CultureInfo.InvariantCulture,
                $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture, $" GROUP BY {fieldExpr}");
            sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {fieldExpr}");
            AppendBinLimit(sql, query);
            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void AppendBinLimit(StringBuilder sql, FeatureQuery query)
    {
        if (query.Limit is { } limit)
        {
            if (limit < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(query), limit, "Bin query limit must be non-negative.");
            }

            sql.Append(CultureInfo.InvariantCulture, $" LIMIT {limit}");
        }
    }

    private static void AppendBinStatisticsColumns(StringBuilder sql, BinDefinition bin)
    {
        if (bin.OutStatistics.HasValue && !bin.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var stat in bin.OutStatistics.Value)
            {
                if (!IsValidFieldName(stat.OnStatisticField))
                {
                    throw new ArgumentException($"Invalid statistic field name: {stat.OnStatisticField}");
                }

                if (!IsValidOutputAlias(stat.OutStatisticFieldName))
                {
                    throw new ArgumentException($"Invalid output statistic field name: {stat.OutStatisticFieldName}");
                }

                var statFieldExpr = GetFieldExpression(stat.OnStatisticField);
                var aggregateExpr = BuildAggregateExpression(stat.StatisticType, statFieldExpr, stat.FieldType);
                sql.Append(CultureInfo.InvariantCulture,
                    $", {aggregateExpr} AS {SanitizeAlias(stat.OutStatisticFieldName)}");
            }
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture,
                $", COUNT({DatabaseSchema.ObjectIdColumn}) AS \"count\"");
        }
    }
}
