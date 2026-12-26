// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string GenericUploadFailureMessage = "Uploaded replica edits failed to apply.";

    private static ReplicaSyncUploadReport CombineWithRecordedLayers(
        ReplicaSyncUploadReport report,
        IReadOnlyDictionary<int, ReplicaUploadRecord> recordedLayers)
    {
        if (recordedLayers.Count == 0)
        {
            return report;
        }

        var replayed = recordedLayers.Select(static entry => new ReplicaLayerApplyResult(
            entry.Key,
            entry.Value.AppliedAdds,
            entry.Value.AppliedUpdates,
            entry.Value.AppliedDeletes,
            entry.Value.Failed,
            entry.Value.Failed ? GenericUploadFailureMessage : null)
        {
            FailureDetails = [.. entry.Value.FailureDetails ?? []]
        }).ToArray();

        return report with
        {
            Success = report.Success && !Array.Exists(replayed, static layer => layer.Failed),
            AppliedAdds = report.AppliedAdds + replayed.Sum(static layer => layer.AppliedAdds),
            AppliedUpdates = report.AppliedUpdates + replayed.Sum(static layer => layer.AppliedUpdates),
            AppliedDeletes = report.AppliedDeletes + replayed.Sum(static layer => layer.AppliedDeletes),
            LayerResults = [.. replayed, .. report.LayerResults.IsDefault ? [] : report.LayerResults]
        };
    }

    private static ServiceLayerEditResult[] CombineAddResults(
        FeatureServerReplicaEditApplier applier,
        IReadOnlyDictionary<int, ReplicaUploadRecord> recordedLayers)
        => [.. recordedLayers.Values
            .SelectMany(static record => record.AddResults ?? [])
            .Concat(applier.AddResults)
            .OrderBy(static layer => layer.Id)];

    internal static ServiceLayerEditResult[] CombineEditResults(
        FeatureServerReplicaEditApplier applier,
        IReadOnlyDictionary<int, ReplicaUploadRecord> recordedLayers)
        => [.. recordedLayers.Values
            .SelectMany(static record => record.EditResults ?? (record.Failed ? [] : record.AddResults ?? []))
            .Concat(applier.LayerEditResults)
            .OrderBy(static layer => layer.Id)];

    private static ServiceLayerEditResult[]? CollectPerRowFailureResults(
        ReplicaSyncUploadReport report,
        IReadOnlyList<ServiceLayerEditResult> layerEditResults)
        => HasPerRowResultsForAllFailures(report, layerEditResults)
            ? layerEditResults.OrderBy(static layer => layer.Id).ToArray()
            : null;

    private static bool HasPerRowResultsForAllFailures(
        ReplicaSyncUploadReport report,
        IReadOnlyList<ServiceLayerEditResult> layerEditResults)
    {
        if (report.LayerResults.IsDefaultOrEmpty)
        {
            return false;
        }

        var withResults = layerEditResults.Select(static result => result.Id).ToHashSet();
        return report.LayerResults
            .Where(static layer => layer.Failed)
            .All(layer =>
                withResults.Contains(layer.PublicLayerId) &&
                string.Equals(layer.FailureMessage, GenericUploadFailureMessage, StringComparison.Ordinal));
    }

    private static string[] DescribeUploadFailure(ReplicaSyncUploadReport report)
    {
        var details = new List<string>();
        foreach (var layer in report.LayerResults.Where(static layer => layer.Failed).OrderBy(static layer => layer.PublicLayerId))
        {
            ImmutableArray<string> reasons = layer.FailureDetails.IsDefaultOrEmpty
                ? [layer.FailureMessage ?? GenericUploadFailureMessage]
                : layer.FailureDetails;
            details.AddRange(reasons.Select(reason =>
                string.Create(CultureInfo.InvariantCulture, $"Layer {layer.PublicLayerId}: {reason}")));
        }

        if (report.FailureMessage is { } message &&
            !string.Equals(message, GenericUploadFailureMessage, StringComparison.Ordinal) &&
            !report.LayerResults.Any(layer => string.Equals(layer.FailureMessage, message, StringComparison.Ordinal)))
        {
            details.Add(message);
        }

        return [.. details];
    }
}
