// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private readonly record struct SyncDownloadBounds(
        long? AcknowledgedServerGen,
        long LastSyncGeneration,
        long CurrentGen);

    private sealed record SyncLayersParseResult(Dictionary<int, long>? LayerServerGens, string? Error)
    {
        public static SyncLayersParseResult Empty { get; } = new(null, null);
        public static SyncLayersParseResult Failure(string error) => new(null, error);
    }

    private readonly record struct SyncLayerEntry(int LayerId, long? ServerGen, string? Error);

    private readonly record struct SyncDownloadContext(HttpContext HttpContext, IChangeTracker ChangeTracker);

    private sealed record SyncDownloadRequest
    {
        public required ReplicaState Replica { get; init; }
        public required ReplicaLayerV2[] ReplicaLayers { get; init; }
        public Dictionary<int, long>? SyncLayerGens { get; init; }
        public required SyncDownloadBounds Bounds { get; init; }
    }

    private sealed record SyncDownloadOutcome
    {
        public required LayerChanges[] Edits { get; init; }
        public required ReplicaInfoLayerServerGeneration[] LayerServerGens { get; init; }
        public required long ThroughGeneration { get; init; }
        public required DeliveryWindowState WindowState { get; init; }
        public required CompactionDownloadMode Mode { get; init; }
        public long? NextResyncTarget { get; init; }
        public IResult? Error { get; init; }
    }

    private static SyncLayersParseResult ParseSyncLayers(
        IReadOnlyDictionary<string, StringValues> values,
        IReadOnlyCollection<int> layerIds)
    {
        var raw = GetValueString(values, "syncLayers");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return SyncLayersParseResult.Empty;
        }

        const string shapeError = "syncLayers must be a JSON array of layer sync objects with an integer id.";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return SyncLayersParseResult.Failure(shapeError);
        }

        using (document)
        {
            return document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0
                ? SyncLayersParseResult.Failure(shapeError)
                : ReadSyncLayerEntries(document.RootElement, layerIds);
        }
    }

    private static SyncLayersParseResult ReadSyncLayerEntries(
        JsonElement entries,
        IReadOnlyCollection<int> layerIds)
    {
        var parsed = new Dictionary<int, long>();
        var seenIds = new HashSet<int>();
        foreach (var element in entries.EnumerateArray())
        {
            var entry = ReadSingleSyncLayerEntry(element, layerIds);
            if (entry.Error is not null)
            {
                return SyncLayersParseResult.Failure(entry.Error);
            }

            if (!seenIds.Add(entry.LayerId))
            {
                return SyncLayersParseResult.Failure($"syncLayers lists layer {entry.LayerId} more than once.");
            }

            if (entry.ServerGen is { } generation)
            {
                parsed[entry.LayerId] = generation;
            }
        }

        return new SyncLayersParseResult(parsed.Count > 0 ? parsed : null, null);
    }

    private static SyncLayerEntry ReadSingleSyncLayerEntry(
        JsonElement entry,
        IReadOnlyCollection<int> layerIds)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(entry, "id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.Number ||
            !idElement.TryGetInt32(out var layerId))
        {
            return new SyncLayerEntry(0, null, "syncLayers must be a JSON array of layer sync objects with an integer id.");
        }

        if (!layerIds.Contains(layerId))
        {
            return new SyncLayerEntry(0, null, $"syncLayers references layer {layerId}, which is not part of this replica.");
        }

        if (ValidateSyncLayerDirection(entry) is { } directionError)
        {
            return new SyncLayerEntry(0, null, directionError);
        }

        if (!TryGetPropertyIgnoreCase(entry, "serverGen", out var genElement))
        {
            return new SyncLayerEntry(layerId, null, null);
        }

        return genElement.ValueKind != JsonValueKind.Number ||
               !genElement.TryGetInt64(out var generation) ||
               generation < 0
            ? new SyncLayerEntry(0, null, "syncLayers serverGen values must be non-negative integers.")
            : new SyncLayerEntry(layerId, generation, null);
    }

    private static string? ValidateSyncLayerDirection(JsonElement entry)
    {
        if (!TryGetPropertyIgnoreCase(entry, "syncDirection", out var directionElement))
        {
            return null;
        }

        const string invalid = "syncLayers syncDirection must be 'download', 'upload', 'bidirectional', or 'none'.";
        if (directionElement.ValueKind != JsonValueKind.String)
        {
            return invalid;
        }

        var normalized = directionElement.GetString()?.Trim();
        return normalized is not null &&
               (string.Equals(normalized, "download", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "upload", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "bidirectional", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "none", StringComparison.OrdinalIgnoreCase))
            ? null
            : invalid;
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
            sinceByLayer[layerId] = syncLayerGens is not null && syncLayerGens.TryGetValue(layerId, out var layerGen)
                ? Math.Min(layerGen, bounds.CurrentGen)
                : fallback;
        }

        return sinceByLayer;
    }

    private static async Task<SyncDownloadOutcome> ExecuteReplicaDownloadAsync(
        SyncDownloadContext context,
        SyncDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var sinceByLayer = ResolveSyncDownloadSinceByLayer(
            [.. request.ReplicaLayers.Select(static layer => layer.PublicLayerId)],
            request.SyncLayerGens,
            request.Bounds);
        var plan = await ResolveCompactedDownloadPlanAsync(
            context.ChangeTracker,
            new CompactionWindowRequest(request.Replica.ResyncTargetGeneration, sinceByLayer, request.Bounds.CurrentGen),
            cancellationToken);
        var (extract, error) = await DeliverExtractWindowAsync(
            context.HttpContext,
            plan.IncludesOwnEdits ? null : request.Replica.ReplicaId,
            request.ReplicaLayers,
            sinceByLayer,
            request.Bounds.CurrentGen,
            DeserializeReplicaScope(request.Replica.ScopeDefinition),
            ReplicaChangeSelection.All,
            returnIdsOnly: false,
            cancellationToken);
        return error is not null
            ? FailedSyncDownload(request.Replica.ResyncTargetGeneration, error)
            : BuildSyncDownloadOutcome(extract!, plan, request.Bounds.CurrentGen);
    }

    private static SyncDownloadOutcome FailedSyncDownload(long? resyncTarget, IResult error) => new()
    {
        Edits = [],
        LayerServerGens = [],
        ThroughGeneration = 0,
        WindowState = DeliveryWindowState.Complete,
        Mode = CompactionDownloadMode.Incremental,
        NextResyncTarget = resyncTarget,
        Error = error
    };

    private static SyncDownloadOutcome BuildSyncDownloadOutcome(
        ReplicaExtractResult extract,
        CompactionDownloadPlan plan,
        long currentGeneration)
    {
        var through = extract.ThroughByLayer.Values.DefaultIfEmpty(currentGeneration).Min();
        var windowState = extract.ExceededTransferLimit ? DeliveryWindowState.MoreRemaining : DeliveryWindowState.Complete;
        var layerGens = extract.ThroughByLayer
            .OrderBy(static entry => entry.Key)
            .Select(static entry => new ReplicaInfoLayerServerGeneration
            {
                Id = entry.Key,
                ServerGen = entry.Value,
                ServerSibGen = entry.Value
            })
            .ToArray();
        return new SyncDownloadOutcome
        {
            Edits = [.. extract.Layers.Select(static layer => layer.Changes)],
            LayerServerGens = layerGens,
            ThroughGeneration = through,
            WindowState = windowState,
            Mode = plan.Mode,
            NextResyncTarget = NextResyncTarget(plan.ActiveResyncTarget, through, windowState)
        };
    }
}
