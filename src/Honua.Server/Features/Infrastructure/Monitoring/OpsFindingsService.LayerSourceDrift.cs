// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleLayerSourceDrift = "layer-source-drift";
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
            _collectionLedger.RecordNoFailure(LayerSourceDriftSourceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _collectionLedger.RecordFailure(
                LayerSourceDriftSourceId,
                OpsFindingsReadFailure.From("layer-source-drift-scan", ex),
                now);
            return new(EvidencePostureFactory.Unavailable(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: SignalValidity), new HashSet<string>());
        }

        foreach (var drift in scan.DriftedLayers)
        {
            findings.Add(BuildLayerSourceDriftFinding(drift, now));
        }

        return new(
            BuildLayerSourceDriftPosture(scan, now),
            scan.UncheckedLayerIds
                .Select(id => OpsFindingId.Create(RuleLayerSourceDrift, LayerSubject(id)))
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
