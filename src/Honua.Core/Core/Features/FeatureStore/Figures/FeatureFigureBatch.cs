// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FeatureStore.Figures;

public sealed record FeatureFigureSource(IFeatureReader Reader, int LayerId, FeatureQuery Query);

// Every figure reads through the caller's feature reader, so the store applies the same layer
// row filters and field masks to each figure as to a feature query. Scalar figures share one
// statistics query; a figure that fails is reported on its own and the others still run.
public sealed class FeatureFigureBatch(FeatureFigureSource source, MetadataV2Object resource, FeatureFigureLimits limits)
{
    private const string GroupCountAlias = "figure_count";
    private const string GroupValueAlias = "figure_value";
    private const string RangeMinAlias = "figure_min";
    private const string RangeMaxAlias = "figure_max";
    private const string BinIndexColumn = "bin_idx";
    private const string BinCountColumn = "count";

    private readonly FeatureFigureSource _source = source with { Query = WithoutPaging(source.Query) };

    private sealed record ScalarFigure(int Index, FeatureFigureRequest Figure, MetadataV2Field? Field);

    public async Task<IReadOnlyList<FeatureFigureOutcome>> RunAsync(
        IReadOnlyList<FeatureFigureRequest> figures,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(figures);
        var outcomes = new FeatureFigureOutcome?[figures.Count];
        var scalars = new List<ScalarFigure>();
        for (var index = 0; index < figures.Count; index++)
        {
            var check = FeatureFigureRules.Validate(figures[index], resource, limits);
            outcomes[index] = check.Failure;
            if (check.Failure is null && IsScalar(figures[index].Kind))
            {
                scalars.Add(new ScalarFigure(index, figures[index], check.Field));
            }
        }

        foreach (var (index, outcome) in await RunScalarsAsync(scalars, cancellationToken).ConfigureAwait(false))
        {
            outcomes[index] = outcome;
        }

        for (var index = 0; index < figures.Count; index++)
        {
            var figure = figures[index];
            outcomes[index] ??= await RunIsolatedAsync(figure, () => RunSetFigureAsync(figure, cancellationToken))
                .ConfigureAwait(false);
        }

        return outcomes!;
    }

    private static bool IsScalar(FeatureFigureKind kind)
        => kind is FeatureFigureKind.Count or FeatureFigureKind.Sum or FeatureFigureKind.Mean
            or FeatureFigureKind.Min or FeatureFigureKind.Max;

    private static FeatureQuery WithoutPaging(FeatureQuery query) => query with
    {
        Limit = null,
        Offset = null,
        OutFields = null,
        OrderBy = null,
        OutStatistics = null,
        GroupByFields = null,
        Having = null,
    };

    private async Task<IReadOnlyList<(int Index, FeatureFigureOutcome Outcome)>> RunScalarsAsync(
        List<ScalarFigure> scalars,
        CancellationToken cancellationToken)
    {
        if (scalars.Count == 0)
        {
            return [];
        }

        try
        {
            return await ReadScalarsAsync(scalars, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFigureFault(exception))
        {
            if (scalars.Count == 1)
            {
                return [(scalars[0].Index, Failure(scalars[0].Figure, exception))];
            }

            var isolated = new List<(int Index, FeatureFigureOutcome Outcome)>(scalars.Count);
            foreach (var scalar in scalars)
            {
                var outcome = await RunIsolatedAsync(
                    scalar.Figure,
                    async () => (await ReadScalarsAsync([scalar], cancellationToken).ConfigureAwait(false))[0].Outcome)
                    .ConfigureAwait(false);
                isolated.Add((scalar.Index, outcome));
            }

            return isolated;
        }
    }

    private async Task<IReadOnlyList<(int Index, FeatureFigureOutcome Outcome)>> ReadScalarsAsync(
        List<ScalarFigure> scalars,
        CancellationToken cancellationToken)
    {
        var statistics = scalars
            .Select(scalar => ScalarStatistic(scalar.Figure.Kind, scalar.Field, ScalarAlias(scalar.Index)))
            .ToImmutableArray();
        var row = await ReadSingleRowAsync(_source.Query with { OutStatistics = statistics }, cancellationToken)
            .ConfigureAwait(false);

        return scalars
            .Select(scalar => (scalar.Index, (FeatureFigureOutcome)new ScalarFigureOutcome(
                scalar.Figure.Name,
                scalar.Figure.Kind,
                ToScalarValue(scalar.Figure.Kind, row?.GetValueOrDefault(ScalarAlias(scalar.Index))))))
            .ToArray();
    }

    private static string ScalarAlias(int index) => string.Create(CultureInfo.InvariantCulture, $"figure_{index}");

    private static StatisticDefinition ScalarStatistic(FeatureFigureKind kind, MetadataV2Field? field, string alias)
        => kind == FeatureFigureKind.Count
            ? Statistic(StatisticType.Count, FieldNames.ObjectId, alias)
            : Statistic(ToStatisticType(kind), field!.Name, alias) with { FieldType = field.Type };

    private static StatisticType ToStatisticType(FeatureFigureKind kind) => kind switch
    {
        FeatureFigureKind.Sum => StatisticType.Sum,
        FeatureFigureKind.Mean => StatisticType.Avg,
        FeatureFigureKind.Min => StatisticType.Min,
        FeatureFigureKind.Max => StatisticType.Max,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a scalar figure."),
    };

    private static StatisticDefinition Statistic(StatisticType type, string field, string alias) => new()
    {
        StatisticType = type,
        OnStatisticField = field,
        OutStatisticFieldName = alias,
    };

    private static object? ToScalarValue(FeatureFigureKind kind, object? raw) => kind switch
    {
        FeatureFigureKind.Count => raw is null ? 0L : Convert.ToInt64(raw, CultureInfo.InvariantCulture),
        _ => ToNumberOrValue(raw),
    };

    // Whole numbers stay integers so 64-bit keys keep every digit; fractions become doubles.
    private static object? ToNumberOrValue(object? raw) => raw switch
    {
        null => null,
        long or int or short => Convert.ToInt64(raw, CultureInfo.InvariantCulture),
        decimal whole when whole == decimal.Truncate(whole) && whole is >= long.MinValue and <= long.MaxValue => (long)whole,
        decimal or double or float => Convert.ToDouble(raw, CultureInfo.InvariantCulture),
        _ => raw,
    };

    private Task<FeatureFigureOutcome> RunSetFigureAsync(FeatureFigureRequest figure, CancellationToken cancellationToken)
    {
        var field = resource.FindVisibleSchemaField(figure.Field)!;
        return figure.Kind == FeatureFigureKind.Histogram
            ? RunHistogramAsync(figure, field, cancellationToken)
            : RunGroupsAsync(figure, field, cancellationToken);
    }

    private async Task<FeatureFigureOutcome> RunGroupsAsync(
        FeatureFigureRequest figure,
        MetadataV2Field field,
        CancellationToken cancellationToken)
    {
        // A numeric or temporal group value is read back through MIN over its own group so it
        // keeps the field's type and orders by value, not as stored text; other types group as is.
        var typedValue = FeatureFigureRules.HasOrderedValues(field.Type);
        var valueColumn = typedValue ? GroupValueAlias : field.Name;
        var query = _source.Query with
        {
            OutStatistics = typedValue
                ? [GroupCount, Statistic(StatisticType.Min, field.Name, GroupValueAlias) with { FieldType = field.Type }]
                : [GroupCount],
            GroupByFields = [field.Name],
            OrderBy = GroupOrdering(FeatureFigureRules.GroupOrder(figure), valueColumn),
            Limit = FeatureFigureRules.GroupLimit(figure),
        };
        var rows = await _source.Reader.QueryStatisticsAsync(_source.LayerId, query, cancellationToken).ConfigureAwait(false);
        var groups = rows
            .Select(row => new FeatureFigureGroup(
                ToNumberOrValue(row.GetValueOrDefault(valueColumn)),
                Convert.ToInt64(row.GetValueOrDefault(GroupCountAlias) ?? 0L, CultureInfo.InvariantCulture)))
            .ToArray();

        return figure.Kind == FeatureFigureKind.Distinct
            ? new DistinctFigureOutcome(figure.Name, groups.Select(group => group.Value).ToArray())
            : new GroupedFigureOutcome(figure.Name, groups);
    }

    private static StatisticDefinition GroupCount => Statistic(StatisticType.Count, FieldNames.ObjectId, GroupCountAlias);

    private static ImmutableArray<OrderByClause> GroupOrdering(FeatureFigureOrder order, string valueColumn) => order switch
    {
        FeatureFigureOrder.CountDescending => [new(GroupCountAlias, ascending: false), new(valueColumn)],
        FeatureFigureOrder.CountAscending => [new(GroupCountAlias), new(valueColumn)],
        FeatureFigureOrder.ValueDescending => [new(valueColumn, ascending: false)],
        _ => [new(valueColumn)],
    };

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

        if (range.Max <= range.Min)
        {
            return new HistogramFigureOutcome(figure.Name, [new FeatureFigureBin(range.Min, range.Max, range.Count ?? 0)]);
        }

        var boundaries = Boundaries(range, FeatureFigureRules.HistogramBins(figure));
        var bin = new BinDefinition { Type = BinType.FixedBoundaries, Field = field.Name, Boundaries = boundaries };
        var rows = await _source.Reader.QueryBinsAsync(_source.LayerId, _source.Query, bin, cancellationToken).ConfigureAwait(false);
        return new HistogramFigureOutcome(figure.Name, CountIntoBins(boundaries, rows));
    }

    private sealed record HistogramRange(double Min, double Max, long? Count);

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
                Convert.ToDouble(min, CultureInfo.InvariantCulture),
                Convert.ToDouble(max, CultureInfo.InvariantCulture),
                Convert.ToInt64(row.GetValueOrDefault(GroupCountAlias) ?? 0L, CultureInfo.InvariantCulture))
            : null;
    }

    private static ImmutableArray<double> Boundaries(HistogramRange range, int bins)
        => Enumerable.Range(0, bins + 1)
            .Select(step => step == bins ? range.Max : range.Min + ((range.Max - range.Min) * step / bins))
            .ToImmutableArray();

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

    private async Task<IReadOnlyDictionary<string, object?>?> ReadSingleRowAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var rows = await _source.Reader.QueryStatisticsAsync(_source.LayerId, query, cancellationToken).ConfigureAwait(false);
        return rows.IsDefaultOrEmpty ? null : rows[0];
    }

    private static async Task<FeatureFigureOutcome> RunIsolatedAsync(
        FeatureFigureRequest figure,
        Func<Task<FeatureFigureOutcome>> run)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFigureFault(exception))
        {
            return Failure(figure, exception);
        }
    }

    private static bool IsFigureFault(Exception exception)
        => exception is not (OperationCanceledException or OutOfMemoryException);

    private static FailedFigureOutcome Failure(FeatureFigureRequest figure, Exception exception) => exception switch
    {
        MaskedFieldReferenceException => new(figure.Name, figure.Kind, new FeatureFigureError(
            FeatureFigureErrorCodes.FieldRestricted, "The figure uses a field this caller cannot read.")),
        NotSupportedException => new(figure.Name, figure.Kind, new FeatureFigureError(
            FeatureFigureErrorCodes.Unsupported, "The collection's data provider cannot compute this figure.")),
        _ => new(figure.Name, figure.Kind, new FeatureFigureError(
            FeatureFigureErrorCodes.Failed, "The figure could not be computed."))
        {
            Cause = exception,
        },
    };
}
