// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Features.FeatureStore.Services;

// Bin rows use the column names the queryBins response declares: lowerBoundary and
// upperBoundary for numeric bins, boundary for date bins and the field itself for
// classification bins. Fixed-boundary bins also carry bin_idx for histogram readers.
internal sealed partial class DuckDBFeatureQueryBuilder
{
    private const string DateBinBoundaryColumn = "boundary";
    private const string BinIndexColumn = "bin_idx";
    private const string RowBinIndexColumn = "__honua_bin_idx";
    private const string RangeMinimumColumn = "__honua_bin_min";
    private const string RangeWidthColumn = "__honua_bin_width";
    private const int DefaultAutoIntervalBinCount = 10;

    private sealed record NumericBinSql
    {
        public required string Value { get; init; }
        public required string RowBinIndex { get; init; }
        public required string LowerBoundary { get; init; }
        public required string UpperBoundary { get; init; }
        public string RangePredicate { get; init; } = string.Empty;
        public string RangeColumns { get; init; } = string.Empty;
        public string RangeGroupColumns { get; init; } = string.Empty;
        public bool ProjectsBinIndex { get; init; }
    }

    private static NumericBinSql DescribeNumericBin(BinDefinition bin, string fieldExpr)
    {
        var valueExpr = $"CAST({fieldExpr} AS DOUBLE)";
        return bin.Type switch
        {
            BinType.FixedInterval => DescribeFixedIntervalBin(bin, valueExpr),
            BinType.AutoInterval => DescribeAutoIntervalBin(bin, valueExpr),
            BinType.FixedBoundaries => DescribeFixedBoundariesBin(bin, valueExpr),
            _ => throw new ArgumentException($"Bin type {bin.Type} is missing its bin definition.", nameof(bin)),
        };
    }

    private static NumericBinSql DescribeFixedIntervalBin(BinDefinition bin, string valueExpr)
    {
        var size = RequireIntervalSize(bin);
        var start = RequireIntervalStart(bin);
        var startSql = SqlNumber(start);
        var sizeSql = SqlNumber(size);
        var rowBinIndex = $"CAST(FLOOR(({valueExpr} - {startSql}) / {sizeSql}) AS BIGINT)";
        var rangePredicate = $" AND isfinite({valueExpr})";
        if (bin.IntervalEnd is { } end)
        {
            if (!double.IsFinite(end) || end <= start)
            {
                throw new ArgumentOutOfRangeException(nameof(bin), end, "IntervalEnd must be a finite value greater than IntervalStart.");
            }

            var rawBins = Math.Ceiling((end - start) / size);
            if (!double.IsFinite(rawBins) || rawBins >= long.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(bin), size, "IntervalSize produces a bin count that exceeds supported bounds.");
            }

            var lastBinIndex = Math.Max(0, (long)rawBins - 1);
            rowBinIndex = $"LEAST({rowBinIndex}, {lastBinIndex.ToString(CultureInfo.InvariantCulture)})";
            rangePredicate += $" AND {valueExpr} >= {startSql} AND {valueExpr} <= {SqlNumber(end)}";
        }

        var lowerBoundary = $"({startSql} + {RowBinIndexColumn} * {sizeSql})";
        return new NumericBinSql
        {
            Value = valueExpr,
            RowBinIndex = rowBinIndex,
            LowerBoundary = lowerBoundary,
            UpperBoundary = $"({lowerBoundary} + {sizeSql})",
            RangePredicate = rangePredicate,
        };
    }

    private static double RequireIntervalSize(BinDefinition bin)
    {
        var size = bin.IntervalSize ?? throw new ArgumentException("A fixed interval bin requires IntervalSize.", nameof(bin));
        if (!double.IsFinite(size) || size <= 0)
        {
            throw new ArgumentException(
                $"Invalid IntervalSize: {size.ToString(CultureInfo.InvariantCulture)}. IntervalSize must be a finite, positive value.");
        }

        return size;
    }

    private static double RequireIntervalStart(BinDefinition bin)
    {
        var start = bin.IntervalStart ?? 0;
        if (!double.IsFinite(start))
        {
            throw new ArgumentOutOfRangeException(nameof(bin), start, "IntervalStart must be a finite value.");
        }

        return start;
    }

    private static NumericBinSql DescribeAutoIntervalBin(BinDefinition bin, string valueExpr)
    {
        var binCount = bin.NumBins ?? DefaultAutoIntervalBinCount;
        if (binCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bin), binCount, "Number of bins must be greater than zero.");
        }

        var binCountSql = binCount.ToString(CultureInfo.InvariantCulture);
        var position = $"CAST(FLOOR(({valueExpr} - {RangeMinimumColumn}) / NULLIF({RangeWidthColumn}, 0)) AS BIGINT)";
        var lowerBoundary = $"({RangeMinimumColumn} + {RowBinIndexColumn} * {RangeWidthColumn})";
        return new NumericBinSql
        {
            Value = valueExpr,
            RowBinIndex = $"LEAST(COALESCE({position}, 0), {binCount - 1})",
            LowerBoundary = lowerBoundary,
            UpperBoundary = $"({lowerBoundary} + {RangeWidthColumn})",
            RangeColumns = $", MIN({valueExpr}) OVER () AS {RangeMinimumColumn}, (MAX({valueExpr}) OVER () - MIN({valueExpr}) OVER ()) / {binCountSql} AS {RangeWidthColumn}",
            RangeGroupColumns = $", {RangeMinimumColumn}, {RangeWidthColumn}",
        };
    }

    private static NumericBinSql DescribeFixedBoundariesBin(BinDefinition bin, string valueExpr)
    {
        if (bin.Boundaries is not { IsDefault: false, Length: >= 2 } boundaries)
        {
            throw new ArgumentException("Fixed boundaries require at least two boundary values.", nameof(bin));
        }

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

        var boundaryList = $"(CAST([{string.Join(", ", boundaries.Select(SqlNumber))}] AS DOUBLE[]))";
        return new NumericBinSql
        {
            Value = valueExpr,
            RowBinIndex = BuildBoundaryCaseSql(bin, boundaries, valueExpr),
            LowerBoundary = $"{boundaryList}[{RowBinIndexColumn} + 1]",
            UpperBoundary = $"{boundaryList}[{RowBinIndexColumn} + 2]",
            RangePredicate = bin.OuterBinsAreOpen
                ? $" AND isfinite({valueExpr})"
                : $" AND {valueExpr} >= {SqlNumber(boundaries[0])} AND {valueExpr} <= {SqlNumber(boundaries[^1])}",
            ProjectsBinIndex = true,
        };
    }

    private static string BuildBoundaryCaseSql(BinDefinition bin, ImmutableArray<double> boundaries, string valueExpr)
    {
        var cases = new StringBuilder("CASE");
        for (var i = 0; i < boundaries.Length - 1; i++)
        {
            var upperComparison = i == boundaries.Length - 2 ? "<=" : "<";
            var lowerLimit = i == 0 && bin.OuterBinsAreOpen ? string.Empty : $" AND {valueExpr} >= {SqlNumber(boundaries[i])}";
            var upperLimit = i == boundaries.Length - 2 && bin.OuterBinsAreOpen
                ? string.Empty
                : $" AND {valueExpr} {upperComparison} {SqlNumber(boundaries[i + 1])}";
            cases.Append(CultureInfo.InvariantCulture, $" WHEN TRUE{lowerLimit}{upperLimit} THEN {i}");
        }

        return cases.Append(" END").ToString();
    }

    private sealed record BinQuerySource(DuckDBLayerMapping Mapping, FeatureQuery Query, string FieldExpr);

    private ParameterizedQuery BuildNumericBinsQuery(BinQuerySource source, BinDefinition bin)
    {
        var mapping = source.Mapping;
        var numericBin = DescribeNumericBin(bin, source.FieldExpr);
        var parameters = new List<object>();
        var paramIndex = 1;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"SELECT {numericBin.LowerBoundary} AS \"lowerBoundary\", {numericBin.UpperBoundary} AS \"upperBoundary\"");
        if (numericBin.ProjectsBinIndex)
        {
            sb.Append(CultureInfo.InvariantCulture, $", {RowBinIndexColumn} AS {BinIndexColumn}");
        }

        AppendBinStatisticColumns(sb, mapping, bin);
        sb.Append(CultureInfo.InvariantCulture,
            $" FROM (SELECT *, {numericBin.RowBinIndex} AS {RowBinIndexColumn} FROM (SELECT *{numericBin.RangeColumns} FROM {mapping.QuotedTableName} WHERE {numericBin.Value} IS NOT NULL{numericBin.RangePredicate}");
        AppendWhereClause(sb, mapping, source.Query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, source.Query, ref paramIndex, parameters);
        sb.Append(CultureInfo.InvariantCulture,
            $") AS bin_source) AS binned_rows GROUP BY {RowBinIndexColumn}{numericBin.RangeGroupColumns} ORDER BY {RowBinIndexColumn}");
        AppendPagination(sb, source.Query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private ParameterizedQuery BuildClassificationBinsQuery(BinQuerySource source, BinDefinition bin)
    {
        var mapping = source.Mapping;
        var fieldExpr = source.FieldExpr;
        var parameters = new List<object>();
        var paramIndex = 1;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"SELECT {fieldExpr}");
        AppendBinStatisticColumns(sb, mapping, bin);
        sb.Append(CultureInfo.InvariantCulture, $" FROM {mapping.QuotedTableName} WHERE 1=1");
        AppendWhereClause(sb, mapping, source.Query, ref paramIndex, parameters);
        AppendSpatialFilter(sb, mapping, source.Query, ref paramIndex, parameters);
        sb.Append(CultureInfo.InvariantCulture, $" GROUP BY {fieldExpr} ORDER BY {fieldExpr}");
        AppendPagination(sb, source.Query, ref paramIndex, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private static void AppendBinStatisticColumns(StringBuilder sb, DuckDBLayerMapping mapping, BinDefinition bin)
    {
        var statisticColumns = BuildStatisticColumns(mapping, bin.OutStatistics);
        sb.Append(string.IsNullOrEmpty(statisticColumns) ? ", COUNT(*) AS count" : $", {statisticColumns}");
    }

    private static string SqlNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
