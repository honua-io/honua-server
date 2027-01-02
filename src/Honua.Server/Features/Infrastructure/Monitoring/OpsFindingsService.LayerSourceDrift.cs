// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleLayerSourceDrift = "layer-source-drift";
    internal const string RuleLayerUnreadable = "layer-unreadable";
    internal const string RuleLayerEmptied = "layer-emptied";
    internal const string LayerSourceDriftSourceId = EvidencePostureVocabulary.SourceIds.FindingsLayerSourceDrift;
    private const string LayerSourceDriftBackendId = "layer-validation-source-drift-probe";

    private readonly ILayerSourceDriftProbe? _layerSourceDriftProbe;

    private sealed record LayerSourceDriftEvaluation(EvidenceSourceEnvelope Source, IReadOnlySet<string> UncheckedFindingIds);

    private async Task<LayerSourceDriftEvaluation> EvaluateLayerSourceDriftAsync(
        DateTimeOffset now,
        List<OpsFinding> findings,
        CancellationToken cancellationToken)
    {
        if (_layerSourceDriftProbe is null)
        {
            return new(EvidencePostureFactory.NotConfigured(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId), new HashSet<string>());
        }

        LayerSourceDriftScanResult scan;
        try
        {
            scan = await _layerSourceDriftProbe.ScanAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return new(EvidencePostureFactory.Unavailable(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: SignalValidity), new HashSet<string>());
        }

        foreach (var drift in scan.DriftedLayers)
        {
            findings.AddRange(BuildLayerFindings(drift, now));
        }

        return new(
            BuildLayerSourceDriftPosture(scan, now),
            scan.UncheckedLayerIds
                .SelectMany(static _ => LayerRules, static (id, rule) => OpsFindingId.Create(rule, LayerSubject(id)))
                .ToHashSet(StringComparer.Ordinal));
    }

    private static OpsFindingSubject LayerSubject(int storageLayerId) => new() { WorkloadId = $"layer:{storageLayerId}" };

    private static EvidenceSourceEnvelope BuildLayerSourceDriftPosture(LayerSourceDriftScanResult scan, DateTimeOffset now)
    {
        var observedAt = scan.OldestObservedAt ?? now;
        if (scan.Truncated || scan.FailedLayerChecks > 0)
        {
            return EvidencePostureFactory.Partial(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId,
                observedAt,
                SignalValidity,
                scan.Truncated
                    ? EvidencePostureVocabulary.ReasonCodes.Truncated
                    : EvidencePostureVocabulary.ReasonCodes.PartialResult);
        }

        return EvidencePostureFactory.Complete(
            LayerSourceDriftSourceId,
            EvidencePostureVocabulary.BackendKinds.DurableStore,
            LayerSourceDriftBackendId,
            observedAt,
            SignalValidity);
    }

    private static readonly string[] LayerRules = [RuleLayerSourceDrift, RuleLayerUnreadable, RuleLayerEmptied];

    private static IEnumerable<OpsFinding> BuildLayerFindings(LayerSourceDriftEntry layer, DateTimeOffset now)
    {
        if (layer.SourceMissing || layer.ChangedColumns.Count > 0)
        {
            yield return BuildLayerSourceDriftFinding(layer, now);
        }

        var source = layer.QualifiedTableName is null ? "its table" : $"table '{layer.QualifiedTableName}'";
        if (layer.ReadFailure is { } failure)
        {
            yield return ToFinding(layer, now, new LayerProblem(RuleLayerUnreadable, layer.ReadRefused ? OpsFindingSeverity.Critical : OpsFindingSeverity.Warning)
            {
                Title = layer.ReadRefused ? $"Layer '{layer.LayerName}' cannot be read" : $"Layer '{layer.LayerName}' did not answer in time",
                Explanation = $"The server could not read one feature from {source}: {failure}. Requests for the layer fail or wait until this ends.",
            });
        }
        else if (layer.LostItsFeatures)
        {
            yield return ToFinding(layer, now, new LayerProblem(RuleLayerEmptied, OpsFindingSeverity.Warning)
            {
                Title = $"Layer '{layer.LayerName}' has lost all its features",
                Explanation = $"The layer had features, and {source} now has none. Users see an empty layer. Load the data again, or refresh the layer's extent if it is meant to be empty.",
            });
        }
    }

    private sealed record LayerProblem(string Rule, OpsFindingSeverity Severity)
    {
        public required string Title { get; init; }

        public required string Explanation { get; init; }
    }

    private static OpsFinding ToFinding(LayerSourceDriftEntry layer, DateTimeOffset now, LayerProblem problem)
    {
        var subject = LayerSubject(layer.StorageLayerId);
        string[] table = layer.QualifiedTableName is { } name ? [$"source-table:{name}"] : [];
        return new OpsFinding
        {
            Id = OpsFindingId.Create(problem.Rule, subject),
            Rule = problem.Rule,
            Severity = problem.Severity,
            Title = problem.Title,
            Explanation = problem.Explanation,
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = [$"layer:{layer.StorageLayerId}", .. table],
        };
    }

    private static OpsFinding BuildLayerSourceDriftFinding(LayerSourceDriftEntry drift, DateTimeOffset now)
    {
        var subject = LayerSubject(drift.StorageLayerId);
        var evidence = new List<string> { $"layer:{drift.StorageLayerId}" };
        if (!string.IsNullOrWhiteSpace(drift.QualifiedTableName))
        {
            evidence.Add($"source-table:{drift.QualifiedTableName}");
        }

        foreach (var column in drift.ChangedColumns)
        {
            evidence.Add($"column:{column}");
        }

        var explanation = drift.SourceMissing
            ? $"Published layer '{drift.LayerName}' (storage layer {drift.StorageLayerId}) cannot read its source table"
                + (drift.QualifiedTableName is null ? "." : $" '{drift.QualifiedTableName}'.")
                + " Restore the source table or remove the layer."
            : $"Published layer '{drift.LayerName}' (storage layer {drift.StorageLayerId}) no longer matches its source table"
                + (drift.QualifiedTableName is null ? "" : $" '{drift.QualifiedTableName}'")
                + $": missing or changed column(s): {string.Join(", ", drift.ChangedColumns)}."
                + " Restore the column(s) or refresh the layer metadata.";

        return new OpsFinding
        {
            Id = OpsFindingId.Create(RuleLayerSourceDrift, subject),
            Rule = RuleLayerSourceDrift,
            Severity = OpsFindingSeverity.Critical,
            Title = $"Source schema drift detected on layer '{drift.LayerName}'",
            Explanation = explanation,
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = evidence,
            RecommendedAction = null,
        };
    }
}
