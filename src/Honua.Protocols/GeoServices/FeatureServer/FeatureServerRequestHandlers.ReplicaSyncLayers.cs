// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private readonly record struct SyncDownloadBounds(
        long? AcknowledgedServerGen,
        long LastSyncGeneration,
        long CurrentGen);

    private static bool TryParseSyncLayers(
        IReadOnlyDictionary<string, StringValues> values,
        IReadOnlyCollection<int> layerIds,
        out Dictionary<int, long>? layerServerGens,
        out string? error)
    {
        layerServerGens = null;
        error = null;
        var raw = GetValueString(values, "syncLayers");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        const string shapeError = "syncLayers must be a JSON array of layer sync objects with an integer id.";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            error = shapeError;
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            {
                error = shapeError;
                return false;
            }

            return TryReadSyncLayerEntries(document.RootElement, layerIds, out layerServerGens, out error);
        }
    }

    private static bool TryReadSyncLayerEntries(
        JsonElement entries,
        IReadOnlyCollection<int> layerIds,
        out Dictionary<int, long>? layerServerGens,
        out string? error)
    {
        layerServerGens = null;
        error = null;
        var parsed = new Dictionary<int, long>();
        var seenIds = new HashSet<int>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(entry, "id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt32(out var layerId))
            {
                error = "syncLayers must be a JSON array of layer sync objects with an integer id.";
                return false;
            }

            if (!layerIds.Contains(layerId))
            {
                error = $"syncLayers references layer {layerId}, which is not part of this replica.";
                return false;
            }

            if (!seenIds.Add(layerId))
            {
                error = $"syncLayers lists layer {layerId} more than once.";
                return false;
            }

            if (!TryValidateSyncLayerDirection(entry, out error))
            {
                return false;
            }

            if (TryGetPropertyIgnoreCase(entry, "serverGen", out var genElement))
            {
                if (genElement.ValueKind != JsonValueKind.Number ||
                    !genElement.TryGetInt64(out var generation) ||
                    generation < 0)
                {
                    error = "syncLayers serverGen values must be non-negative integers.";
                    return false;
                }

                parsed[layerId] = generation;
            }
        }

        layerServerGens = parsed.Count > 0 ? parsed : null;
        return true;
    }

    private static bool TryValidateSyncLayerDirection(JsonElement entry, out string? error)
    {
        error = null;
        if (!TryGetPropertyIgnoreCase(entry, "syncDirection", out var directionElement))
        {
            return true;
        }

        if (directionElement.ValueKind != JsonValueKind.String)
        {
            error = "syncLayers syncDirection must be 'download', 'upload', 'bidirectional', or 'none'.";
            return false;
        }

        var normalized = directionElement.GetString()?.Trim();
        if (normalized is not null &&
            (string.Equals(normalized, "download", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "upload", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "bidirectional", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalized, "none", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        error = "syncLayers syncDirection must be 'download', 'upload', 'bidirectional', or 'none'.";
        return false;
    }

    private static Dictionary<int, long> ResolveSyncDownloadSinceByLayer(
        IReadOnlyCollection<int> layerIds,
        Dictionary<int, long>? syncLayerGens,
        SyncDownloadBounds bounds)
    {
        var fallback = bounds.AcknowledgedServerGen is { } acknowledged
            ? Math.Min(acknowledged, bounds.CurrentGen)
            : bounds.LastSyncGeneration;
        var sinceByLayer = new Dictionary<int, long>(layerIds.Count);
        foreach (var layerId in layerIds)
        {
            var requested = syncLayerGens is not null && syncLayerGens.TryGetValue(layerId, out var layerGen)
                ? Math.Min(layerGen, bounds.CurrentGen)
                : fallback;
            sinceByLayer[layerId] = requested;
        }

        return sinceByLayer;
    }
}
