// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

internal sealed class SpatialAggregationSummaryFeatureReader : IFeatureReader
{
    private readonly long _totalCount;
    private readonly long _cellCount;
    private readonly Func<FeatureQuery, long>? _onCount;
    private readonly Func<FeatureQuery, ImmutableArray<IReadOnlyDictionary<string, object?>>>? _onStatistics;

    public int ReturnedCellCount { get; init; } = 1;
    public double HistogramMin { get; init; }
    public double HistogramMax { get; init; } = 100d;
    public int GroupedRowCount { get; init; } = 1;

    public FeatureQuery? LastFeatureQuery { get; private set; }
    public FeatureQuery? LastGroupedStatisticsQuery { get; private set; }
    public H3AggregationQuery? LastH3Query { get; private set; }

    public SpatialAggregationSummaryFeatureReader(long totalCount = 5L, long cellCount = 3L)
    {
        _totalCount = totalCount;
        _cellCount = cellCount;
    }

    public SpatialAggregationSummaryFeatureReader(
        Func<FeatureQuery, long> onCount,
        Func<FeatureQuery, ImmutableArray<IReadOnlyDictionary<string, object?>>> onStatistics)
        : this()
    {
        _onCount = onCount;
        _onStatistics = onStatistics;
    }

    public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => Task.FromResult(_onCount is not null ? _onCount(query) : 4L);

    public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        if (_onStatistics is not null)
        {
            return Task.FromResult(_onStatistics(query));
        }

        if (query.GroupByFields is { IsDefaultOrEmpty: false } groupByFields)
        {
            LastGroupedStatisticsQuery = query;
            return Task.FromResult(BuildGroupedRows(query, groupByFields[0]));
        }

        return Task.FromResult(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(BuildTotalsRow(query)));
    }

    private ImmutableArray<IReadOnlyDictionary<string, object?>> BuildGroupedRows(FeatureQuery query, string groupField)
    {
        var countAlias = query.OutStatistics?.FirstOrDefault().OutStatisticFieldName ?? "count";
        var takeCount = query.Limit is > 0 ? Math.Min(GroupedRowCount, query.Limit.Value) : GroupedRowCount;
        var groupedRows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(takeCount);
        for (var i = 0; i < takeCount; i++)
        {
            groupedRows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [groupField] = i == 0 ? "test" : $"group_{i}",
                [countAlias] = 2L
            });
        }

        return groupedRows.MoveToImmutable();
    }

    private Dictionary<string, object?> BuildTotalsRow(FeatureQuery query)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var statistic in query.OutStatistics ?? ImmutableArray<StatisticDefinition>.Empty)
        {
            row[statistic.OutStatisticFieldName] = statistic.StatisticType switch
            {
                StatisticType.Count => (object)_totalCount,
                StatisticType.Sum => 42d,
                StatisticType.Avg => 8.4d,
                StatisticType.Min => HistogramMin,
                StatisticType.Max => HistogramMax,
                _ => 0d
            };
        }

        return row;
    }

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId,
        string fieldName,
        TemporalPropertyType propertyType,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
        int layerId,
        FeatureQuery query,
        DateBinDefinition dateBin,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId,
        FeatureQuery query,
        BinDefinition binDefinition,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId,
        FeatureQuery query,
        H3AggregationQuery h3Query,
        CancellationToken cancellationToken = default)
    {
        LastFeatureQuery = query;
        LastH3Query = h3Query;
        if (h3Query.SummaryDefinitions is { IsDefaultOrEmpty: false } summaryDefinitions
            && summaryDefinitions.Any(summary => summary.Kind == SpatialAggregationSummaryKind.Histogram && (!summary.HistogramMin.HasValue || !summary.HistogramMax.HasValue)))
        {
            throw new InvalidOperationException("Histogram cell summaries must have finite bounds before query execution.");
        }

        var cellHistogramJson = BuildCellHistogramJson(h3Query);
        var takeCount = h3Query.MaxCells is > 0 ? Math.Min(ReturnedCellCount, h3Query.MaxCells.Value) : ReturnedCellCount;
        var rows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(takeCount);
        for (var i = 0; i < takeCount; i++)
        {
            rows.Add(CreateCellRow(i, cellHistogramJson));
        }

        return Task.FromResult(rows.MoveToImmutable());
    }

    private string BuildCellHistogramJson(H3AggregationQuery h3Query)
    {
        var histogramSummary = h3Query.SummaryDefinitions is { IsDefaultOrEmpty: false } summaryDefinitions
            ? summaryDefinitions.FirstOrDefault(summary => summary.Kind == SpatialAggregationSummaryKind.Histogram)
            : default;
        return histogramSummary is { HistogramMin: { } hMin, HistogramMax: { } hMax } && hMin.CompareTo(hMax) == 0
            ? string.Format(CultureInfo.InvariantCulture, "{{\"kind\":\"histogram\",\"buckets\":[{{\"min\":{0},\"max\":{1},\"count\":{2},\"includeMin\":true,\"includeMax\":true}}]}}", hMin, hMax, _cellCount)
            : "{\"kind\":\"histogram\",\"buckets\":[{\"min\":0,\"max\":50,\"count\":1,\"includeMin\":true,\"includeMax\":false},{\"min\":50,\"max\":100,\"count\":2,\"includeMin\":true,\"includeMax\":true}]}";
    }

    private Dictionary<string, object?> CreateCellRow(int index, string cellHistogramJson)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["cellIndex"] = index == 0 ? "8928308280fffff" : $"8928308280fff{index:x2}",
            ["cellGeometry"] = "{\"type\":\"Polygon\",\"coordinates\":[[[-122.5,37.5],[-122.4,37.5],[-122.4,37.6],[-122.5,37.6],[-122.5,37.5]]]}",
            ["featureCount"] = _cellCount,
            ["byCategory"] = "{\"kind\":\"category\",\"buckets\":[{\"value\":\"test\",\"count\":3}],\"otherCount\":0,\"nullCount\":0}",
            ["valueHistogram"] = cellHistogramJson,
            ["valueRanges"] = "{\"kind\":\"range\",\"buckets\":[{\"id\":\"low\",\"label\":\"Low\",\"min\":0,\"max\":50,\"count\":1,\"includeMin\":true,\"includeMax\":false},{\"id\":\"high\",\"label\":\"High\",\"min\":50,\"max\":100,\"count\":2,\"includeMin\":true,\"includeMax\":true}]}"
        };
}
