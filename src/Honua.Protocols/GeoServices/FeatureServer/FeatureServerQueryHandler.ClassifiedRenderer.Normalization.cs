// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    internal sealed record NormalizedClassBreakSpec
    {
        public required string ClassificationField { get; init; }
        public required string NormalizationField { get; init; }
        public required MetadataV2FieldType FieldType { get; init; }
        internal required ClassificationMethod Method { get; init; }
        public required int BreakCount { get; init; }
    }

    [RequiresPublishedLayerScope]
    private async Task<(double MinValue, double[] Breaks)> ComputeNormalizedClassBreaksAsync(
        FilteredLayer layer,
        NormalizedClassBreakSpec spec,
        CancellationToken cancellationToken)
    {
        var sqlFilter = WithNonNullSqlFilter(layer, spec.ClassificationField, spec.NormalizationField);
        var filteredLayer = layer with { Filter = new RendererFilter(layer.Filter.Where, sqlFilter) };
        var count = await CountClassificationValuesAsync(filteredLayer, spec, cancellationToken).ConfigureAwait(false);
        if (count <= 0)
        {
            return (0d, []);
        }

        if (count > MaxClassificationValueCount)
        {
            throw new InvalidOperationException(
                $"Normalized classification does not support layers with more than {MaxClassificationValueCount} features.");
        }

        var query = BuildNormalizedClassificationQuery(filteredLayer.Filter, spec);
        var result = await _queryExecutor.QueryWithValidationAsync(
            layer.Context.Service,
            layer.Context.Resource,
            layer.Context.Publication,
            layer.Context.StorageLayerId,
            query,
            cancellationToken).ConfigureAwait(false);

        if (result.HasMoreResults)
        {
            throw new InvalidOperationException(
                $"Normalized classification does not support layers with more than {MaxClassificationValueCount} features.");
        }

        return result.Items.IsDefaultOrEmpty
            ? (0d, [])
            : ComputeClassBreaksFromNormalizedFeatures(result.Items, spec);
    }

    private SqlFragment? WithNonNullSqlFilter(
        FilteredLayer layer,
        string primaryField,
        string? secondaryField = null)
    {
        FilterExpression predicate = new UnaryExpression(
            UnaryOperator.IsNotNull,
            new PropertyReference(primaryField));

        if (!string.IsNullOrWhiteSpace(secondaryField)
            && !string.Equals(primaryField, secondaryField, StringComparison.OrdinalIgnoreCase))
        {
            predicate = new BinaryExpression(
                predicate,
                BinaryOperator.And,
                new UnaryExpression(UnaryOperator.IsNotNull, new PropertyReference(secondaryField)));
        }

        var translation = _filterExpressionService.Translate(
            predicate,
            layer.Context.Resource.WithoutHiddenSchemaFields());

        return translation is { IsSuccess: true, SqlFilter: { } notNullSql }
            ? SqlFragmentHelpers.CombineSqlFilters(layer.Filter.SqlFilter, notNullSql)
            : layer.Filter.SqlFilter;
    }

    [RequiresPublishedLayerScope]
    private async Task<long> CountClassificationValuesAsync(
        FilteredLayer layer,
        NormalizedClassBreakSpec spec,
        CancellationToken cancellationToken)
    {
        var countQuery = new FeatureQuery
        {
            Where = layer.Filter.Where,
            SqlFilter = layer.Filter.SqlFilter,
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = spec.ClassificationField,
                    OutStatisticFieldName = "count_value",
                    FieldType = spec.FieldType
                }
            ]
        };

        var countRows = await _queryExecutor.QueryStatisticsAsync(
            layer.Context.Service,
            layer.Context.Resource,
            layer.Context.Publication,
            layer.Context.StorageLayerId,
            countQuery,
            cancellationToken).ConfigureAwait(false);
        return countRows.IsDefaultOrEmpty ? 0L : (long)(ToDouble(GetStat(countRows[0], "count_value")) ?? 0d);
    }

    private static FeatureQuery BuildNormalizedClassificationQuery(
        RendererFilter filter,
        NormalizedClassBreakSpec spec)
        => new()
        {
            Where = filter.Where,
            SqlFilter = filter.SqlFilter,
            OutFields = string.Equals(spec.ClassificationField, spec.NormalizationField, StringComparison.OrdinalIgnoreCase)
                ? [spec.ClassificationField]
                : [spec.ClassificationField, spec.NormalizationField],
            ExcludeAttributes = false,
            Limit = MaxClassificationValueCount
        };

    internal static (double MinValue, double[] Breaks) ComputeClassBreaksFromNormalizedFeatures(
        IReadOnlyList<Feature> items,
        NormalizedClassBreakSpec spec)
    {
        var values = ExtractNormalizedRatios(items, spec);
        if (values.Length == 0)
        {
            return (0d, []);
        }

        var min = values[0];
        var max = values[^1];
        if (max <= min)
        {
            return (min, [max]);
        }

        return spec.Method switch
        {
            ClassificationMethod.EqualInterval => (min, BuildEqualIntervalBreaks(min, max, spec.BreakCount)),
            ClassificationMethod.StandardDeviation => ComputeStandardDeviationBreaksFromSorted(values, spec.BreakCount),
            ClassificationMethod.Quantile => (min, BuildQuantileBreaks(values, spec.BreakCount)),
            ClassificationMethod.NaturalBreaks => (min, BuildNaturalBreaks(values, spec.BreakCount)),
            _ => (min, BuildEqualIntervalBreaks(min, max, spec.BreakCount))
        };
    }

    private static double[] ExtractNormalizedRatios(
        IReadOnlyList<Feature> items,
        NormalizedClassBreakSpec spec)
    {
        var values = new List<double>(items.Count);
        foreach (var feature in items)
        {
            var ratio = ComputeNormalizedRatio(feature, spec);
            if (ratio.HasValue)
            {
                values.Add(ratio.Value);
            }
        }

        values.Sort();
        return [.. values];
    }

    private static double? ComputeNormalizedRatio(
        Feature feature,
        NormalizedClassBreakSpec spec)
    {
        if (!feature.Attributes.TryGetValue(spec.ClassificationField, out var rawValue) ||
            !feature.Attributes.TryGetValue(spec.NormalizationField, out var rawNorm))
        {
            return null;
        }

        var numerator = ToDouble(rawValue);
        var denominator = ToDouble(rawNorm);
        if (!numerator.HasValue || !denominator.HasValue || denominator.Value == 0d)
        {
            return null;
        }

        var candidate = numerator.Value / denominator.Value;
        return double.IsFinite(candidate) ? candidate : null;
    }

    private static (double MinValue, double[] Breaks) ComputeStandardDeviationBreaksFromSorted(
        double[] sorted,
        int breakCount)
    {
        var min = sorted[0];
        var max = sorted[^1];
        if (sorted.Length < 2)
        {
            return (min, BuildEqualIntervalBreaks(min, max, breakCount));
        }

        var mean = 0d;
        var sumSqDiff = 0d;
        for (var i = 0; i < sorted.Length; i++)
        {
            var delta = sorted[i] - mean;
            mean += delta / (i + 1);
            sumSqDiff += delta * (sorted[i] - mean);
        }

        var stddev = Math.Sqrt(sumSqDiff / (sorted.Length - 1));
        if (!double.IsFinite(stddev) || stddev <= 0d)
        {
            return (min, BuildEqualIntervalBreaks(min, max, breakCount));
        }

        return (min, BuildStandardDeviationBreaks(min, max, mean, stddev));
    }
}
