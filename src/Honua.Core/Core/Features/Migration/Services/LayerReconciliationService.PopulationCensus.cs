// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class LayerReconciliationService
{
    private enum TopologyVerdict
    {
        Unknown,
        Valid,
        Invalid,
        Failed
    }

    private sealed class TopologyBatchCall
    {
        public required string SourceLayerId { get; init; }
        public required IBatchGeometryTopologyValidator Validator { get; init; }
        public required List<int> Indexes { get; init; }
        public required List<byte[]> Wkbs { get; init; }
        public required TopologyVerdict[] Verdicts { get; init; }
    }

    private readonly record struct FeatureClassificationInput(
        PopulationComparisonSummary Summary,
        Feature Feature,
        TopologyVerdict Verdict);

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
            summary, features, cancellationToken).ConfigureAwait(false);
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
            if (summary.TopologyCheckFailed)
            {
                summary.Sampled += features.Count - featureIndex - 1;
                return;
            }
        }
    }

    private async Task<(TopologyVerdict[] Verdicts, bool Failed)> EvaluateBatchTopologyAsync(
        PopulationComparisonSummary summary,
        List<Feature> features,
        CancellationToken cancellationToken)
    {
        var verdicts = new TopologyVerdict[features.Count];
        if (_topologyValidator is not IBatchGeometryTopologyValidator batchValidator)
        {
            return (verdicts, false);
        }

        var (indexes, wkbs) = CollectTopologyBatchInputs(summary.Census, features);
        if (wkbs.Count == 0)
        {
            return (verdicts, false);
        }

        return await ExecuteTopologyBatchAsync(
            new TopologyBatchCall
            {
                SourceLayerId = summary.SourceLayerId,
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

    private async Task<(TopologyVerdict[] Verdicts, bool Failed)> ExecuteTopologyBatchAsync(
        TopologyBatchCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            var topology = await call.Validator.ValidateTopologiesAsync(call.Wkbs, cancellationToken)
                .ConfigureAwait(false);
            if (topology.Count != call.Indexes.Count)
            {
                Log.BatchTopologyCountMismatch(_logger, call.SourceLayerId, topology.Count, call.Indexes.Count);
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
            Log.ProbeFailed(_logger, call.SourceLayerId, "topology", exception);
            return (call.Verdicts, true);
        }
    }

    private async Task<TopologyVerdict> ValidateSingleTopologyAsync(
        string sourceLayerId,
        byte[]? wkb,
        CancellationToken cancellationToken)
    {
        if (_topologyValidator is null || wkb is not { Length: > 0 })
        {
            return TopologyVerdict.Invalid;
        }

        try
        {
            var result = await _topologyValidator.ValidateTopologyAsync(wkb, cancellationToken).ConfigureAwait(false);
            return result.IsValid ? TopologyVerdict.Valid : TopologyVerdict.Invalid;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ProbeFailed(_logger, sourceLayerId, "topology", ex);
            return TopologyVerdict.Failed;
        }
    }

    private async Task ClassifyFeatureAgainstCensusAsync(
        FeatureClassificationInput input,
        CancellationToken cancellationToken)
    {
        var (summary, feature, _) = input;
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
            await RecordTopologyClassificationAsync(input, cancellationToken).ConfigureAwait(false);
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

    private async Task RecordTopologyClassificationAsync(
        FeatureClassificationInput input,
        CancellationToken cancellationToken)
    {
        var (summary, feature, verdict) = input;
        var resolved = verdict == TopologyVerdict.Unknown
            ? await ValidateSingleTopologyAsync(summary.SourceLayerId, feature.Geometry, cancellationToken).ConfigureAwait(false)
            : verdict;
        if (resolved == TopologyVerdict.Failed)
        {
            summary.TopologyCheckFailed = true;
            return;
        }

        if (resolved == TopologyVerdict.Valid) { summary.Rewrites++; } else { summary.InheritedInvalid++; }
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

        var migrationLosses = CountUnconvertedLosses(census, summary) + summary.SampledLosses;
        var ratio = summary.SampledPresent == 0 ? 1d : (double)summary.SampledPresentValid / summary.SampledPresent;
        var reason = AppendCappedScanReason(
            DescribeCensusGeometry(migrationLosses, summary.InheritedNull, summary.InheritedInvalid, summary.Rewrites),
            summary);

        return new MigrationReconciliationGeometryProbe
        {
            Sampled = summary.Sampled,
            Valid = summary.Valid,
            Ratio = ratio,
            InheritedSourceDefects = summary.InheritedNull + summary.InheritedInvalid,
            MigrationLosses = migrationLosses,
            SourceDefectRewrites = summary.Rewrites,
            ScanCapped = summary.ScanCapped,
            Classification = ClassifyStreamedGeometry(migrationLosses, summary),
            Reason = reason
        };
    }

    private static int CountUnconvertedLosses(SourceGeometryCensus census, PopulationComparisonSummary summary)
        => census.UnconvertedTargetFeatureIds.Count(
            targetId => !summary.WellFormedUnconvertedIds.Contains(targetId));

    private static string ClassifyStreamedGeometry(int migrationLosses, PopulationComparisonSummary summary)
        => migrationLosses > 0
            ? MigrationReconciliationClassifications.Fail
            : summary.Rewrites > 0 || summary.ScanCapped
                ? MigrationReconciliationClassifications.Warn
                : MigrationReconciliationClassifications.Pass;

    private static string? AppendCappedScanReason(string? reason, PopulationComparisonSummary summary)
    {
        if (!summary.ScanCapped)
        {
            return reason;
        }

        var capReason =
            $"Target geometry comparison stopped after {MaxComparisonPages} pages ({summary.Sampled} features inspected); remaining features were not verified.";
        return reason is null ? capReason : reason + " " + capReason;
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

    private static void CollectAttributeKeys(IReadOnlyList<Feature> features, HashSet<string> targetFields)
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

    private static partial class Log
    {
        [LoggerMessage(8022, LogLevel.Warning,
            "Layer reconciliation batch topology validator returned {ActualCount} result(s) for {ExpectedCount} geometries on source layer '{SourceLayerId}'")]
        public static partial void BatchTopologyCountMismatch(
            ILogger logger,
            string sourceLayerId,
            int actualCount,
            int expectedCount);
    }
}
