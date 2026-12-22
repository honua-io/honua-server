// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class LayerReconciliationService
{
    private enum TopologyVerdict
    {
        Unknown,
        Valid,
        Invalid
    }

    private sealed class PopulationScanRequest
    {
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

    private sealed class PopulationComparisonSummary(SourceGeometryCensus census)
    {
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
        public SourceGeometryCensus Census { get; } = census;
    }

    private sealed class ComparisonProbeRequest
    {
        public required LayerReconciliationLayerInput Layer { get; init; }
        public required FeatureQuery CompiledQuery { get; init; }
        public long? TargetCount { get; init; }
        public int? GeometryOutputSrid { get; init; }
        public required LayerReconciliationOptions Options { get; init; }
    }

    private async Task<ComparisonProbeResult> ReadComparisonProbeAsync(
        ComparisonProbeRequest request,
        CancellationToken cancellationToken)
    {
        var result = new ComparisonProbeResult();
        var layer = request.Layer;
        var pagePopulation = layer.SourceGeometry is not null && layer.SourceHasGeometry;
        try
        {
            if (pagePopulation)
            {
                await ReadStreamedComparisonAsync(
                    result,
                    new PopulationScanRequest
                    {
                        TargetLayerId = layer.TargetHonuaLayerId!.Value,
                        CompiledQuery = request.CompiledQuery,
                        KnownPopulation = request.TargetCount,
                        OutputSrid = request.GeometryOutputSrid,
                        Census = layer.SourceGeometry!
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result.Sample = await _featureReader.QueryAsync(
                    layer.TargetHonuaLayerId!.Value,
                    request.CompiledQuery with
                    {
                        Limit = Math.Clamp(request.Options.SampleSize, MinSampleSize, MaxSampleSize),
                        OutputSrid = request.GeometryOutputSrid
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.ReaderFailure = "Target catalog sample query failed; manual review required.";
            Log.ProbeFailed(_logger, layer.SourceLayerId, "sample", ex);
        }

        return result;
    }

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

    private async Task<(PopulationComparisonSummary? Summary, bool PopulationUnread)> StreamComparisonPopulationAsync(
        PopulationScanRequest request,
        CancellationToken cancellationToken)
    {
        var summary = new PopulationComparisonSummary(request.Census);
        var offset = 0;
        long total = 0;
        var freshFeatures = new List<Feature>(ComparisonPageSize);
        for (var pageIndex = 0; pageIndex < MaxComparisonPages; pageIndex++)
        {
            var page = await _featureReader.QueryAsync(
                request.TargetLayerId,
                request.CompiledQuery with
                {
                    Limit = ComparisonPageSize,
                    Offset = offset,
                    OutputSrid = request.OutputSrid
                },
                cancellationToken).ConfigureAwait(false);
            if (page.Items.IsDefaultOrEmpty)
            {
                break;
            }

            if (page.TotalCount > 0)
            {
                total = page.TotalCount;
            }

            CollectFreshFeatures(page.Items, summary.SeenIds, freshFeatures);
            if (freshFeatures.Count == 0)
            {
                return HandleRepeatedPage(summary, request.KnownPopulation);
            }

            await AccumulatePopulationPageAsync(summary, freshFeatures, cancellationToken).ConfigureAwait(false);
            offset += page.Items.Length;
            if (!ShouldContinuePaging(page, request.KnownPopulation, summary.SeenIds.Count))
            {
                break;
            }
        }

        return FinalizePopulationScan(summary, request.KnownPopulation, total);
    }

    private static void CollectFreshFeatures(
        System.Collections.Immutable.ImmutableArray<Feature> items,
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
        long? knownPopulation)
        => knownPopulation is { } expected && summary.SeenIds.Count >= expected
            ? (summary, false)
            : (null, true);

    private static bool ShouldContinuePaging(QueryResult<Feature> page, long? knownPopulation, int seenCount)
        => page.HasMoreResults
            || (page.Items.Length >= ComparisonPageSize && knownPopulation is { } expected && seenCount < expected);

    private static (PopulationComparisonSummary? Summary, bool PopulationUnread) FinalizePopulationScan(
        PopulationComparisonSummary summary,
        long? knownPopulation,
        long total)
        => knownPopulation is { } expected && (summary.SeenIds.Count != expected || (total > 0 && total != expected))
            ? (null, true)
            : (summary, false);

    private async Task AccumulatePopulationPageAsync(
        PopulationComparisonSummary summary,
        List<Feature> features,
        CancellationToken cancellationToken)
    {
        CollectAttributeKeys(features, summary.TargetFields);
        if (summary.TopologyCheckFailed)
        {
            summary.Sampled += features.Count;
            return;
        }

        var (batchValidity, failed) = await EvaluateBatchTopologyAsync(
            summary.Census, features, cancellationToken).ConfigureAwait(false);
        if (failed)
        {
            summary.TopologyCheckFailed = true;
            summary.Sampled += features.Count;
            return;
        }

        for (var featureIndex = 0; featureIndex < features.Count; featureIndex++)
        {
            await ClassifyFeatureAgainstCensusAsync(
                new FeatureClassificationInput(summary, features[featureIndex], batchValidity[featureIndex]),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct FeatureClassificationInput(
        PopulationComparisonSummary Summary,
        Feature Feature,
        TopologyVerdict Verdict);

    private async Task<(TopologyVerdict[] Verdicts, bool Failed)> EvaluateBatchTopologyAsync(
        SourceGeometryCensus census,
        List<Feature> features,
        CancellationToken cancellationToken)
    {
        var verdicts = new TopologyVerdict[features.Count];
        if (_topologyValidator is not IBatchGeometryTopologyValidator batchValidator)
        {
            return (verdicts, false);
        }

        var (indexes, wkbs) = CollectTopologyBatchInputs(census, features);
        if (wkbs.Count == 0)
        {
            return (verdicts, false);
        }

        return await ExecuteTopologyBatchAsync(
            new TopologyBatchCall
            {
                Validator = batchValidator,
                Indexes = indexes,
                Wkbs = wkbs,
                Verdicts = verdicts
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static (List<int> Indexes, List<byte[]> Wkbs) CollectTopologyBatchInputs(
        SourceGeometryCensus census,
        List<Feature> features)
    {
        var indexes = new List<int>();
        var wkbs = new List<byte[]>();
        for (var index = 0; index < features.Count; index++)
        {
            var feature = features[index];
            if (RequiresTopologyValidation(census, feature.Id) && feature.Geometry is { Length: > 0 } wkb)
            {
                indexes.Add(index);
                wkbs.Add(wkb);
            }
        }

        return (indexes, wkbs);
    }

    private static bool RequiresTopologyValidation(SourceGeometryCensus census, long featureId)
        => census.InvalidTargetFeatureIds.Contains(featureId)
            && !census.AbsentTargetFeatureIds.Contains(featureId)
            && !census.UnconvertedTargetFeatureIds.Contains(featureId);

    private sealed class TopologyBatchCall
    {
        public required IBatchGeometryTopologyValidator Validator { get; init; }
        public required List<int> Indexes { get; init; }
        public required List<byte[]> Wkbs { get; init; }
        public required TopologyVerdict[] Verdicts { get; init; }
    }

    private static async Task<(TopologyVerdict[] Verdicts, bool Failed)> ExecuteTopologyBatchAsync(
        TopologyBatchCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            var topology = await call.Validator.ValidateTopologiesAsync(call.Wkbs, cancellationToken)
                .ConfigureAwait(false);
            if (topology.Count != call.Indexes.Count)
            {
                return (call.Verdicts, true);
            }

            for (var index = 0; index < call.Indexes.Count; index++)
            {
                call.Verdicts[call.Indexes[index]] = topology[index].IsValid
                    ? TopologyVerdict.Valid
                    : TopologyVerdict.Invalid;
            }

            return (call.Verdicts, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (call.Verdicts, true);
        }
    }

    private async Task ClassifyFeatureAgainstCensusAsync(
        FeatureClassificationInput input,
        CancellationToken cancellationToken)
    {
        var (summary, feature, verdict) = input;
        var census = summary.Census;
        summary.Sampled++;
        var wellFormed = RecordWellFormedGeometry(summary, feature);
        if (census.AbsentTargetFeatureIds.Contains(feature.Id))
        {
            if (wellFormed) { summary.Rewrites++; } else { summary.InheritedNull++; }
            return;
        }

        if (RequiresTopologyValidation(census, feature.Id))
        {
            var validTopology = verdict switch
            {
                TopologyVerdict.Valid => true,
                TopologyVerdict.Invalid => false,
                _ => await IsTopologicallyValidAsync(feature.Geometry, cancellationToken).ConfigureAwait(false)
            };
            if (validTopology) { summary.Rewrites++; } else { summary.InheritedInvalid++; }
            return;
        }

        summary.SampledPresent++;
        if (wellFormed)
        {
            summary.SampledPresentValid++;
            return;
        }

        if (!census.UnconvertedTargetFeatureIds.Contains(feature.Id))
        {
            summary.SampledLosses++;
        }
    }

    private static bool RecordWellFormedGeometry(PopulationComparisonSummary summary, Feature feature)
    {
        var wellFormed = IsGeometryWellFormed(feature.Geometry);
        if (!wellFormed)
        {
            return false;
        }

        summary.Valid++;
        if (summary.Census.UnconvertedTargetFeatureIds.Contains(feature.Id))
        {
            summary.WellFormedUnconvertedIds.Add(feature.Id);
        }

        return true;
    }

    private static MigrationReconciliationGeometryProbe BuildStreamedGeometryProbe(
        SourceGeometryCensus census,
        PopulationComparisonSummary? summary,
        string? readerFailure)
    {
        if (summary is null)
        {
            return FailedGeometryProbe(0, readerFailure ?? "Target sample query returned no result; cannot inspect geometry validity.");
        }

        if (summary.TopologyCheckFailed)
        {
            return FailedGeometryProbe(summary.Sampled, "Target topology could not be verified against the source census.");
        }

        var unconvertedLosses = census.UnconvertedTargetFeatureIds.Count(
            targetId => !summary.WellFormedUnconvertedIds.Contains(targetId));
        var migrationLosses = unconvertedLosses + summary.SampledLosses;
        var ratio = summary.SampledPresent == 0 ? 1d : (double)summary.SampledPresentValid / summary.SampledPresent;
        var classification = migrationLosses > 0
            ? MigrationReconciliationClassifications.Fail
            : summary.Rewrites > 0 ? MigrationReconciliationClassifications.Warn : MigrationReconciliationClassifications.Pass;

        return new MigrationReconciliationGeometryProbe
        {
            Sampled = summary.Sampled,
            Valid = summary.Valid,
            Ratio = ratio,
            InheritedSourceDefects = summary.InheritedNull + summary.InheritedInvalid,
            MigrationLosses = migrationLosses,
            SourceDefectRewrites = summary.Rewrites,
            Classification = classification,
            Reason = DescribeCensusGeometry(migrationLosses, summary.InheritedNull, summary.InheritedInvalid, summary.Rewrites)
        };
    }

    private static MigrationReconciliationGeometryProbe FailedGeometryProbe(int sampled, string reason)
        => new()
        {
            Sampled = sampled,
            Valid = 0,
            Ratio = 0d,
            Classification = MigrationReconciliationClassifications.Fail,
            Reason = reason
        };

    private static void CollectAttributeKeys(List<Feature> features, HashSet<string> targetFields)
    {
        foreach (var feature in features)
        {
            if (feature.Attributes is null)
            {
                continue;
            }

            foreach (var key in feature.Attributes.Keys.Where(static k => !string.IsNullOrWhiteSpace(k)))
            {
                targetFields.Add(key.Trim());
            }
        }
    }
}
