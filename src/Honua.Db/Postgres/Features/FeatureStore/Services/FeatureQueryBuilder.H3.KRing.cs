// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private const double WebMercatorWorldWidthMeters = 40_075_016.68557849;
    private const double MaxWebMercatorLatitudeDegrees = 85.05112878;

    private static readonly double[] _h3MaxEdgeLengthMeters =
    [
        1_281_256.0, 483_056.0, 182_513.0, 68_979.0, 26_072.0, 9_854.0, 3_725.0, 1_406.0,
        531.0, 201.0, 76.0, 29.0, 11.0, 4.1, 1.55, 0.59
    ];

    internal static double ComputeH3MaxCellDiameterWebMercator(int resolution, double yMin, double yMax)
    {
        var clamped = Math.Clamp(resolution, 0, _h3MaxEdgeLengthMeters.Length - 1);
        var (_, latMin) = WebMercatorMath.WebMercatorToLonLat(0d, yMin);
        var (_, latMax) = WebMercatorMath.WebMercatorToLonLat(0d, yMax);
        var maxAbsLat = Math.Min(Math.Max(Math.Abs(latMin), Math.Abs(latMax)), MaxWebMercatorLatitudeDegrees);
        var cosLat = Math.Cos(maxAbsLat * Math.PI / 180d);
        var diameter = 2.2d * _h3MaxEdgeLengthMeters[clamped] / cosLat;
        return Math.Min(diameter, WebMercatorWorldWidthMeters);
    }

    private static void AppendH3KRingInnerMomentColumns(StringBuilder sql, H3AggregationQuery h3Query)
    {
        sql.Append(", COUNT(*) AS \"_h3_count\"");
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var summary in h3Query.SummaryDefinitions.Value)
            {
                if (summary.Kind == SpatialAggregationSummaryKind.Avg)
                {
                    AppendKRingAverageMoments(sql, summary.Id, GetRequiredSummaryFieldExpression(summary));
                }
            }

            return;
        }

        if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var stat in h3Query.OutStatistics.Value)
            {
                if (stat.StatisticType == StatisticType.Avg)
                {
                    AppendKRingAverageMoments(sql, stat.OutStatisticFieldName, GetFieldExpression(stat.OnStatisticField));
                }
                else if (stat.StatisticType is StatisticType.Stddev or StatisticType.Var)
                {
                    AppendKRingSpreadMoments(sql, stat.OutStatisticFieldName, GetFieldExpression(stat.OnStatisticField));
                }
            }
        }
    }

    private static void AppendKRingAverageMoments(StringBuilder sql, string outputName, string fieldExpr)
    {
        var numericExpr = BuildNullableNumericExpression(fieldExpr);
        var sumAlias = SanitizeAlias(outputName + "__h3sum");
        var cntAlias = SanitizeAlias(outputName + "__h3cnt");
        sql.Append(CultureInfo.InvariantCulture, $", SUM({numericExpr}) AS {sumAlias}, COUNT({numericExpr}) AS {cntAlias}");
    }

    private static void AppendKRingSpreadMoments(StringBuilder sql, string outputName, string fieldExpr)
    {
        AppendKRingAverageMoments(sql, outputName, fieldExpr);
        var numericExpr = BuildNullableNumericExpression(fieldExpr);
        var sumSqAlias = SanitizeAlias(outputName + "__h3sumsq");
        sql.Append(CultureInfo.InvariantCulture, $", SUM(({numericExpr}) * ({numericExpr})) AS {sumSqAlias}");
    }

    private static void AppendH3KRingReaggregate(StringBuilder sql, H3AggregationQuery h3Query)
    {
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var summary in h3Query.SummaryDefinitions.Value)
            {
                AppendKRingSummaryReaggregate(sql, summary);
            }

            return;
        }

        if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var stat in h3Query.OutStatistics.Value)
            {
                AppendKRingStatisticReaggregate(sql, stat.StatisticType, stat.OutStatisticFieldName);
            }

            return;
        }

        sql.Append(", SUM(a.\"count\") AS \"count\"");
    }

    private static void AppendKRingSummaryReaggregate(StringBuilder sql, SpatialAggregationSummaryDefinition summary)
    {
        if (summary.Kind is SpatialAggregationSummaryKind.Category
            or SpatialAggregationSummaryKind.Histogram
            or SpatialAggregationSummaryKind.Range)
        {
            var alias = SanitizeAlias(summary.Id);
            sql.Append(CultureInfo.InvariantCulture, $", MAX(a.{alias}) AS {alias}");
            return;
        }

        AppendKRingStatisticReaggregate(sql, ToStatisticType(summary.Kind), summary.Id);
    }

    private static void AppendKRingStatisticReaggregate(StringBuilder sql, StatisticType statisticType, string outputName)
    {
        var alias = SanitizeAlias(outputName);
        var sumAlias = SanitizeAlias(outputName + "__h3sum");
        var cntAlias = SanitizeAlias(outputName + "__h3cnt");
        var sumSqAlias = SanitizeAlias(outputName + "__h3sumsq");

        if (statisticType == StatisticType.Avg)
        {
            sql.Append(CultureInfo.InvariantCulture,
                $", CASE WHEN SUM(a.{cntAlias}) > 0 THEN (SUM(a.{sumAlias}) / SUM(a.{cntAlias}))::double precision ELSE NULL END AS {alias}");
            return;
        }

        if (statisticType is StatisticType.Var or StatisticType.Stddev)
        {
            var varianceExpr = string.Create(
                CultureInfo.InvariantCulture,
                $"GREATEST(0::numeric, (SUM(a.{sumSqAlias}) - (SUM(a.{sumAlias}) * SUM(a.{sumAlias})) / SUM(a.{cntAlias})) / (SUM(a.{cntAlias}) - 1))");
            var finalExpr = statisticType == StatisticType.Stddev ? $"SQRT({varianceExpr})" : varianceExpr;
            sql.Append(CultureInfo.InvariantCulture,
                $", CASE WHEN SUM(a.{cntAlias}) > 1 THEN ({finalExpr})::double precision ELSE NULL END AS {alias}");
            return;
        }

        var outerAgg = statisticType switch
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
