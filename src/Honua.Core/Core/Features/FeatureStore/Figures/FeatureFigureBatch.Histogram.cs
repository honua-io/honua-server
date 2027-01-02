// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Figures;

public sealed partial class FeatureFigureBatch
{
    private sealed record HistogramRange(double Min, double Max, long? Count)
    {
        public bool CoversEveryValue => Count is not null;
    }

    private async Task<FeatureFigureOutcome> RunHistogramAsync(
        FeatureFigureRequest figure,
        MetadataV2Field field,
        CancellationToken cancellationToken)
    {
        var range = figure is { Min: { } min, Max: { } max }
            ? new HistogramRange(min, max, Count: null)
            : await ReadRangeAsync(field, cancellationToken).ConfigureAwait(false);
        if (range is null)
        {
            return new HistogramFigureOutcome(figure.Name, []);
        }

        if (!double.IsFinite(range.Min) || !double.IsFinite(range.Max))
        {
            throw new InvalidOperationException("Histogram range bounds must be finite numbers.");
        }

        if (range.Max <= range.Min)
        {
            return new HistogramFigureOutcome(figure.Name, [new FeatureFigureBin(range.Min, range.Max, range.Count ?? 0)]);
        }

        var boundaries = Boundaries(range, FeatureFigureRules.HistogramBins(figure));
        var bin = new BinDefinition
        {
            Type = BinType.FixedBoundaries,
            Field = field.Name,
            Boundaries = boundaries,
            OuterBinsAreOpen = range.CoversEveryValue,
        };
        var rows = await _source.Reader.QueryBinsAsync(_source.LayerId, _source.Query, bin, cancellationToken).ConfigureAwait(false);
        return new HistogramFigureOutcome(figure.Name, CountIntoBins(boundaries, rows));
    }

    private async Task<HistogramRange?> ReadRangeAsync(MetadataV2Field field, CancellationToken cancellationToken)
    {
        var query = _source.Query with
        {
            OutStatistics =
            [
                Statistic(StatisticType.Min, field.Name, RangeMinAlias) with { FieldType = field.Type },
                Statistic(StatisticType.Max, field.Name, RangeMaxAlias) with { FieldType = field.Type },
                Statistic(StatisticType.Count, field.Name, GroupCountAlias),
            ],
        };
        var row = await ReadSingleRowAsync(query, cancellationToken).ConfigureAwait(false);
        return row?.GetValueOrDefault(RangeMinAlias) is { } min && row.GetValueOrDefault(RangeMaxAlias) is { } max
            ? new HistogramRange(
                ToBoundary(min),
                ToBoundary(max),
                Convert.ToInt64(row.GetValueOrDefault(GroupCountAlias) ?? 0L, CultureInfo.InvariantCulture))
            : null;
    }

    private static double ToBoundary(object value)
        => value is BigInteger number ? (double)number : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static ImmutableArray<double> Boundaries(HistogramRange range, int bins)
    {
        var span = range.Max - range.Min;
        var width = double.IsFinite(span) ? span / bins : (range.Max / bins) - (range.Min / bins);
        var builder = ImmutableArray.CreateBuilder<double>(bins + 1);
        builder.Add(range.Min);
        for (var step = 1; step < bins; step++)
        {
            var boundary = range.Min + (width * step);
            if (!double.IsFinite(boundary))
            {
                var t = (double)step / bins;
                boundary = ((1.0 - t) * range.Min) + (t * range.Max);
            }

            if (boundary > builder[^1] && boundary < range.Max)
            {
                builder.Add(boundary);
            }
        }

        builder.Add(range.Max);
        return builder.ToImmutable();
    }

    private static FeatureFigureBin[] CountIntoBins(
        ImmutableArray<double> boundaries,
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows)
    {
        var counts = new long[boundaries.Length - 1];
        foreach (var row in rows)
        {
            if (row.GetValueOrDefault(BinIndexColumn) is { } index)
            {
                counts[Convert.ToInt32(index, CultureInfo.InvariantCulture)] +=
                    Convert.ToInt64(row.GetValueOrDefault(BinCountColumn) ?? 0L, CultureInfo.InvariantCulture);
            }
        }

        return counts
            .Select((count, index) => new FeatureFigureBin(boundaries[index], boundaries[index + 1], count))
            .ToArray();
    }
}
