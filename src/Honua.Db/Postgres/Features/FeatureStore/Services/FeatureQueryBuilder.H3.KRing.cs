// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private const double WebMercatorWorldWidthMeters = 40_075_016.68557849;
    private const double MaxWebMercatorLatitudeDegrees = 85.05112878;
    private const double MetersPerLatitudeDegree = 110_574d;

    // The edge lengths are averages: the widest cell of a resolution is up to three average edges across.
    private const double MaxCellDiameterInAverageEdges = 3d;

    private static readonly double[] _h3AverageEdgeLengthMeters =
    [
        1_281_256.0, 483_056.0, 182_513.0, 68_979.0, 26_072.0, 9_854.0, 3_725.0, 1_406.0,
        531.0, 201.0, 76.0, 29.0, 11.0, 4.1, 1.55, 0.59
    ];

    internal static double ComputeH3MaxCellDiameterWebMercator(int resolution, double yMin, double yMax)
    {
        var clamped = Math.Clamp(resolution, 0, _h3AverageEdgeLengthMeters.Length - 1);
        var groundDiameter = MaxCellDiameterInAverageEdges * _h3AverageEdgeLengthMeters[clamped];
        var (_, latMin) = WebMercatorMath.WebMercatorToLonLat(0d, yMin);
        var (_, latMax) = WebMercatorMath.WebMercatorToLonLat(0d, yMax);
        // A cell that touches the tile reaches one diameter further poleward, where the projection stretches it more.
        var maxAbsLat = Math.Min(
            Math.Max(Math.Abs(latMin), Math.Abs(latMax)) + groundDiameter / MetersPerLatitudeDegree,
            MaxWebMercatorLatitudeDegrees);
        return Math.Min(groundDiameter / Math.Cos(maxAbsLat * Math.PI / 180d), WebMercatorWorldWidthMeters);
    }

    private static void AppendH3KRingInnerMomentColumns(StringBuilder sql, H3AggregationQuery h3Query)
    {
        sql.Append(", COUNT(*) AS \"_h3_count\"");
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var (position, summary) in h3Query.SummaryDefinitions.Value.Index())
            {
                if (summary.Kind == SpatialAggregationSummaryKind.Avg)
                {
                    AppendKRingAverageMoments(
                        sql, new KRingMomentColumns(position), BuildKRingMomentValue(GetRequiredSummaryFieldExpression(summary), summary.FieldType));
                }
            }

            return;
        }

        if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var (position, stat) in h3Query.OutStatistics.Value.Index())
            {
                if (stat.StatisticType is StatisticType.Avg or StatisticType.Stddev or StatisticType.Var)
                {
                    var columns = new KRingMomentColumns(position);
                    var value = BuildKRingMomentValue(GetFieldExpression(stat.OnStatisticField), stat.FieldType);
                    AppendKRingAverageMoments(sql, columns, value);
                    if (stat.StatisticType != StatisticType.Avg)
                    {
                        sql.Append(CultureInfo.InvariantCulture, $", SUM(({value}) * ({value})) AS {columns.SumOfSquares}");
                    }
                }
            }
        }
    }

    private static string BuildKRingMomentValue(string fieldExpr, MetadataV2FieldType? fieldType)
        => IsFractionalFieldType(fieldType)
            ? BuildFiniteNumericExpression($"NULLIF(({fieldExpr})::text, '')")
            : BuildNullableNumericExpression(fieldExpr);

    private static void AppendKRingAverageMoments(StringBuilder sql, KRingMomentColumns columns, string value)
        => sql.Append(CultureInfo.InvariantCulture, $", SUM({value}) AS {columns.Sum}, COUNT({value}) AS {columns.Count}");

    // Named by position: a suffix on the caller's output name could pass PostgreSQL's 63-byte identifier limit.
    private readonly record struct KRingMomentColumns(int Position)
    {
        public string Sum => SanitizeAlias(string.Create(CultureInfo.InvariantCulture, $"_h3_sum_{Position}"));

        public string Count => SanitizeAlias(string.Create(CultureInfo.InvariantCulture, $"_h3_count_{Position}"));

        public string SumOfSquares => SanitizeAlias(string.Create(CultureInfo.InvariantCulture, $"_h3_sumsq_{Position}"));
    }

    private static void AppendH3KRingReaggregate(StringBuilder sql, H3AggregationQuery h3Query)
    {
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var (position, summary) in h3Query.SummaryDefinitions.Value.Index())
            {
                AppendKRingSummaryReaggregate(sql, summary, new KRingMomentColumns(position));
            }

            return;
        }

        if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var (position, stat) in h3Query.OutStatistics.Value.Index())
            {
                AppendKRingStatisticReaggregate(
                    sql, (stat.StatisticType, stat.OutStatisticFieldName), new KRingMomentColumns(position));
            }

            return;
        }

        sql.Append(", SUM(a.\"count\") AS \"count\"");
    }

    private static void AppendKRingSummaryReaggregate(
        StringBuilder sql, SpatialAggregationSummaryDefinition summary, KRingMomentColumns columns)
    {
        if (summary.Kind is SpatialAggregationSummaryKind.Category
            or SpatialAggregationSummaryKind.Histogram
            or SpatialAggregationSummaryKind.Range)
        {
            var alias = SanitizeAlias(summary.Id);
            sql.Append(CultureInfo.InvariantCulture, $", MAX(a.{alias}) AS {alias}");
            return;
        }

        AppendKRingStatisticReaggregate(sql, (ToStatisticType(summary.Kind), summary.Id), columns);
    }

    private static void AppendKRingStatisticReaggregate(
        StringBuilder sql, (StatisticType Type, string OutputName) statistic, KRingMomentColumns columns)
    {
        var alias = SanitizeAlias(statistic.OutputName);

        if (statistic.Type == StatisticType.Avg)
        {
            sql.Append(CultureInfo.InvariantCulture,
                $", CASE WHEN SUM(a.{columns.Count}) > 0 THEN (SUM(a.{columns.Sum}) / SUM(a.{columns.Count}))::double precision ELSE NULL END AS {alias}");
            return;
        }

        if (statistic.Type is StatisticType.Var or StatisticType.Stddev)
        {
            var varianceExpr = string.Create(
                CultureInfo.InvariantCulture,
                $"GREATEST(0::numeric, (SUM(a.{columns.SumOfSquares}) - (SUM(a.{columns.Sum}) * SUM(a.{columns.Sum})) / SUM(a.{columns.Count})) / (SUM(a.{columns.Count}) - 1))");
            var finalExpr = statistic.Type == StatisticType.Stddev ? $"SQRT({varianceExpr})" : varianceExpr;
            sql.Append(CultureInfo.InvariantCulture,
                $", CASE WHEN SUM(a.{columns.Count}) > 1 THEN ({finalExpr})::double precision ELSE NULL END AS {alias}");
            return;
        }

        var outerAgg = statistic.Type switch
        {
            StatisticType.Count => "SUM",
            StatisticType.Sum => "SUM",
            StatisticType.Min => "MIN",
            StatisticType.Max => "MAX",
            _ => "SUM"
        };
        sql.Append(CultureInfo.InvariantCulture, $", {outerAgg}(a.{alias}) AS {alias}");
    }
}
