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

    private async Task<EvidenceSourceEnvelope> EvaluateLayerSourceDriftAsync(
        DateTimeOffset now,
        List<OpsFinding> findings,
        CancellationToken cancellationToken)
    {
        if (_layerSourceDriftProbe is null)
        {
            return EvidencePostureFactory.NotConfigured(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId);
        }

        LayerSourceDriftScanResult scan;
        try
        {
            scan = await _layerSourceDriftProbe.ScanAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return EvidencePostureFactory.Unavailable(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: SignalValidity);
        }

        foreach (var drift in scan.DriftedLayers)
        {
            findings.Add(BuildLayerSourceDriftFinding(drift, now));
        }

        return BuildLayerSourceDriftPosture(scan, now);
    }

    private static EvidenceSourceEnvelope BuildLayerSourceDriftPosture(LayerSourceDriftScanResult scan, DateTimeOffset now)
    {
        if (scan.Truncated || scan.FailedLayerChecks > 0)
        {
            return EvidencePostureFactory.Partial(
                LayerSourceDriftSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                LayerSourceDriftBackendId,
                now,
                SignalValidity,
                scan.Truncated
                    ? EvidencePostureVocabulary.ReasonCodes.Truncated
                    : EvidencePostureVocabulary.ReasonCodes.PartialResult);
        }

        return EvidencePostureFactory.Complete(
            LayerSourceDriftSourceId,
            EvidencePostureVocabulary.BackendKinds.DurableStore,
            LayerSourceDriftBackendId,
            now,
            SignalValidity);
    }

    private static OpsFinding BuildLayerSourceDriftFinding(LayerSourceDriftEntry drift, DateTimeOffset now)
    {
        var subject = new OpsFindingSubject { WorkloadId = $"layer:{drift.StorageLayerId}" };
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
