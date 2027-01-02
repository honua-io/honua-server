// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class LayerReconciliationService
{
    private sealed class ComparisonProbeRequest
    {
        public required LayerReconciliationLayerInput Layer { get; init; }
        public required Task<FeatureQuery> QueryTask { get; init; }
        public long? TargetCount { get; init; }
        public int? GeometryOutputSrid { get; init; }
        public required LayerReconciliationOptions Options { get; init; }
    }

    private sealed class PopulationScanRequest
    {
        public required string SourceLayerId { get; init; }
        public required int TargetLayerId { get; init; }
        public required FeatureQuery CompiledQuery { get; init; }
        public long? KnownPopulation { get; init; }
        public int? OutputSrid { get; init; }
        public required SourceGeometryCensus Census { get; init; }
    }

    private sealed class ComparisonProbeResult
    {
        public QueryResult<Feature>? Sample { get; set; }
        public PopulationComparisonSummary? PopulationSummary { get; set; }
        public string? ReaderFailure { get; set; }
        public bool CensusDisagrees { get; set; }
    }

    private sealed class PopulationComparisonSummary(string sourceLayerId, SourceGeometryCensus census)
    {
        public string SourceLayerId { get; } = sourceLayerId;
        public HashSet<long> SeenIds { get; } = [];
        public HashSet<string> TargetFields { get; } = new(StringComparer.Ordinal);
        public HashSet<long> WellFormedUnconvertedIds { get; } = [];
        public int Sampled { get; set; }
        public int Valid { get; set; }
        public int InheritedNull { get; set; }
        public int InheritedInvalid { get; set; }
        public int Rewrites { get; set; }
        public int SampledPresent { get; set; }
        public int SampledPresentValid { get; set; }
        public int SampledLosses { get; set; }
        public bool TopologyCheckFailed { get; set; }
        public bool ScanCapped { get; set; }
        public SourceGeometryCensus Census { get; } = census;
    }

    [RequiresPublishedLayerScope]
    private async Task<ComparisonProbeResult> ReadComparisonProbeAsync(
        ComparisonProbeRequest request,
        CancellationToken cancellationToken)
    {
        var result = new ComparisonProbeResult();
        var layer = request.Layer;
        try
        {
            var compiledQuery = await request.QueryTask.ConfigureAwait(false);
            if (layer.SourceGeometry is not null && layer.SourceHasGeometry)
            {
                await ReadStreamedComparisonAsync(result, ToPopulationScanRequest(request, compiledQuery), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var limit = Math.Clamp(request.Options.SampleSize, MinSampleSize, MaxSampleSize);
                var query = compiledQuery with { Limit = limit, OutputSrid = request.GeometryOutputSrid };
                result.Sample = await _featureReader.QueryAsync(layer.TargetHonuaLayerId!.Value, query, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.ReaderFailure = "Target catalog sample query failed; manual review required.";
            Log.ProbeFailed(_logger, layer.SourceLayerId, "sample", ex);
        }

        return result;
    }

    private static PopulationScanRequest ToPopulationScanRequest(ComparisonProbeRequest request, FeatureQuery compiledQuery)
        => new()
        {
            SourceLayerId = request.Layer.SourceLayerId,
            TargetLayerId = request.Layer.TargetHonuaLayerId!.Value,
            CompiledQuery = compiledQuery,
            KnownPopulation = request.TargetCount,
            OutputSrid = request.GeometryOutputSrid,
            Census = request.Layer.SourceGeometry!
        };

    [RequiresPublishedLayerScope]
    private async Task ReadStreamedComparisonAsync(
        ComparisonProbeResult result,
        PopulationScanRequest request,
        CancellationToken cancellationToken)
    {
        var streamed = await StreamComparisonPopulationAsync(request, cancellationToken).ConfigureAwait(false);
        if (streamed.PopulationUnread)
        {
            result.ReaderFailure = "Target geometry comparison did not cover the filtered population; manual review required.";
            result.CensusDisagrees = request.KnownPopulation is not null;
            return;
        }

        result.PopulationSummary = streamed.Summary;
    }

    [RequiresPublishedLayerScope]
    private async Task<(PopulationComparisonSummary? Summary, bool PopulationUnread)> StreamComparisonPopulationAsync(
        PopulationScanRequest request,
        CancellationToken cancellationToken)
    {
        var summary = new PopulationComparisonSummary(request.SourceLayerId, request.Census);
        var offset = 0;
        long total = 0;
        var freshFeatures = new List<Feature>(ComparisonPageSize);
        for (var pageIndex = 0; pageIndex < MaxComparisonPages; pageIndex++)
        {
            var pageQuery = request.CompiledQuery with { Limit = ComparisonPageSize, Offset = offset, OutputSrid = request.OutputSrid };
            var page = await _featureReader.QueryAsync(request.TargetLayerId, pageQuery, cancellationToken).ConfigureAwait(false);
            if (page.Items.IsDefaultOrEmpty)
            {
                break;
            }

            total = page.TotalCount > 0 ? page.TotalCount : total;
            CollectFreshFeatures(page.Items, summary.SeenIds, freshFeatures);
            if (freshFeatures.Count == 0)
            {
                return HandleRepeatedPage(summary, request.KnownPopulation, total);
            }

            await AccumulatePopulationPageAsync(summary, freshFeatures, cancellationToken).ConfigureAwait(false);
            offset += page.Items.Length;
            if (!ShouldContinuePaging(page, request.KnownPopulation, summary.SeenIds.Count))
            {
                break;
            }

            if (pageIndex == MaxComparisonPages - 1)
            {
                summary.ScanCapped = true;
            }
        }

        return FinalizePopulationScan(summary, request.KnownPopulation, total);
    }

    private static void CollectFreshFeatures(
        ImmutableArray<Feature> items,
        HashSet<long> seenIds,
        List<Feature> freshFeatures)
    {
        freshFeatures.Clear();
        foreach (var feature in items)
        {
            if (seenIds.Add(feature.Id))
            {
                freshFeatures.Add(feature);
            }
        }
    }

    private static (PopulationComparisonSummary? Summary, bool PopulationUnread) HandleRepeatedPage(
        PopulationComparisonSummary summary,
        long? knownPopulation,
        long total)
        => knownPopulation is null
            ? (null, true)
            : FinalizePopulationScan(summary, knownPopulation, total);

    private static bool ShouldContinuePaging(QueryResult<Feature> page, long? knownPopulation, int seenCount)
        => page.HasMoreResults
            || (page.Items.Length >= ComparisonPageSize && knownPopulation is { } expected && seenCount < expected);

    private static (PopulationComparisonSummary? Summary, bool PopulationUnread) FinalizePopulationScan(
        PopulationComparisonSummary summary,
        long? knownPopulation,
        long total)
    {
        if (knownPopulation is not { } expected)
        {
            return (summary, false);
        }

        if ((total > 0 && total != expected) || summary.SeenIds.Count > expected)
        {
            return (null, true);
        }

        if (summary.ScanCapped)
        {
            return (summary, false);
        }

        return summary.SeenIds.Count != expected
            ? (null, true)
            : (summary, false);
    }
}
