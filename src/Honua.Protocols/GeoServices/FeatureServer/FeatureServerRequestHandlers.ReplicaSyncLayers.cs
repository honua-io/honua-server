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

    private sealed record SyncLayersParseResult(
        Dictionary<int, long>? LayerServerGens,
        Dictionary<int, string>? LayerDirections,
        string? Error)
    {
        public static SyncLayersParseResult Empty { get; } = new(null, null, null);
        public static SyncLayersParseResult Failure(string error) => new(null, null, error);
    }

    private readonly record struct SyncLayerEntry(int LayerId, long? ServerGen, string? Direction)
    {
        public string? Error { get; init; }

        public static SyncLayerEntry Failure(string error) => new() { Error = error };
    }

    private readonly record struct SyncDownloadContext(HttpContext HttpContext, IChangeTracker ChangeTracker);

    private sealed record SyncDownloadRequest
    {
        public required ReplicaState Replica { get; init; }
        public required ReplicaLayerV2[] ReplicaLayers { get; init; }
        public required IReadOnlySet<int> DownloadLayerIds { get; init; }
        public Dictionary<int, long>? SyncLayerGens { get; init; }
        public required SyncDownloadBounds Bounds { get; init; }
    }

    private sealed record SyncDownloadOutcome
    {
        public required LayerChanges[] Edits { get; init; }
        public required ReplicaInfoLayerServerGeneration[] LayerServerGens { get; init; }
        public required long ThroughGeneration { get; init; }
        public required bool ExceededTransferLimit { get; init; }
        public required bool StartsFullResync { get; init; }
        public required ResyncProgress NextResync { get; init; }
        public IResult? Error { get; init; }

        // A full resync starts over, so the stored watermark follows what the client holds even when that is lower.
        public long WatermarkAfter(long storedGeneration)
            => StartsFullResync ? ThroughGeneration : ClampDownloadWatermark(storedGeneration, ThroughGeneration);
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
        var directions = new Dictionary<int, string>();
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

            if (entry.Direction is { } direction)
            {
                directions[entry.LayerId] = direction;
            }
        }

        return new SyncLayersParseResult(parsed.Count > 0 ? parsed : null, directions.Count > 0 ? directions : null, null);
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
            return SyncLayerEntry.Failure("syncLayers must be a JSON array of layer sync objects with an integer id.");
        }

        if (!layerIds.Contains(layerId))
        {
            return SyncLayerEntry.Failure($"syncLayers references layer {layerId}, which is not part of this replica.");
        }

        var (direction, directionError) = ReadSyncLayerDirection(entry);
        if (directionError is not null)
        {
            return SyncLayerEntry.Failure(directionError);
        }

        if (!TryGetPropertyIgnoreCase(entry, "serverGen", out var genElement))
        {
            return new SyncLayerEntry(layerId, null, direction);
        }

        return genElement.ValueKind != JsonValueKind.Number ||
               !genElement.TryGetInt64(out var generation) ||
               generation < 0
            ? SyncLayerEntry.Failure("syncLayers serverGen values must be non-negative integers.")
            : new SyncLayerEntry(layerId, generation, direction);
    }

    private static (SyncLayersParseResult? Parsed, Dictionary<int, long>? LayerServerGens, (string Title, string Message)? Error)
        ReadSyncLayerOptions(IReadOnlyDictionary<string, StringValues> values, int[] publicLayerIds)
    {
        var parsed = ParseSyncLayers(values, publicLayerIds);
        if (parsed.Error is not null)
        {
            return (null, null, ("Invalid syncLayers parameter", parsed.Error));
        }

        if (!TryParseLayerServerGens(values, out var requestedLayerServerGens, out var layerServerGensError))
        {
            return (null, null, ("Invalid layerServerGens parameter", layerServerGensError!));
        }

        var (merged, mergeError) = MergeSyncLayerGenerations(parsed.LayerServerGens, requestedLayerServerGens, publicLayerIds);
        return mergeError is not null
            ? (null, null, ("Invalid layerServerGens parameter", mergeError))
            : (parsed, merged, null);
    }

    private static (Dictionary<int, long>? Merged, string? Error) MergeSyncLayerGenerations(
        Dictionary<int, long>? syncLayerGens,
        Dictionary<int, long>? requestedLayerServerGens,
        IReadOnlyCollection<int> layerIds)
    {
        if (requestedLayerServerGens is null)
        {
            return (syncLayerGens, null);
        }

        foreach (var layerId in requestedLayerServerGens.Keys)
        {
            if (!layerIds.Contains(layerId))
            {
                return (null, $"layerServerGens references layer {layerId}, which is not part of this replica.");
            }
        }

        if (syncLayerGens is null)
        {
            return (requestedLayerServerGens, null);
        }

        var merged = new Dictionary<int, long>(syncLayerGens);
        foreach (var (layerId, generation) in requestedLayerServerGens)
        {
            if (merged.TryGetValue(layerId, out var existing) && existing != generation)
            {
                return (null, $"layerServerGens disagrees with syncLayers for layer {layerId}.");
            }

            merged[layerId] = generation;
        }

        return (merged, null);
    }

    private static Dictionary<int, long> ResolveHeldGenerations(
        int[] layerIds,
        Dictionary<int, long>? syncLayerGens,
        SyncDownloadBounds bounds)
    {
        var fallback = bounds.AcknowledgedServerGen is { } acknowledged
            ? Math.Min(acknowledged, bounds.CurrentGen)
            : bounds.LastSyncGeneration;
        var sinceByLayer = new Dictionary<int, long>(layerIds.Length);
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
        var heldByLayer = ResolveHeldGenerations(
            [.. request.ReplicaLayers.Select(static layer => layer.PublicLayerId)],
            request.SyncLayerGens,
            request.Bounds);
        ReplicaLayerV2[] downloadLayers =
            [.. request.ReplicaLayers.Where(layer => request.DownloadLayerIds.Contains(layer.PublicLayerId))];
        var sinceByLayer = heldByLayer
            .Where(entry => request.DownloadLayerIds.Contains(entry.Key))
            .ToDictionary();
        var plan = await ResolveCompactedDownloadPlanAsync(
            context.ChangeTracker,
            new CompactionWindowRequest
            {
                Resync = ResyncOf(request.Replica),
                HeldGenerations = heldByLayer.Values,
                SinceByLayer = sinceByLayer,
                CurrentGeneration = request.Bounds.CurrentGen,
            },
            cancellationToken);
        var (extract, error) = await DeliverExtractWindowAsync(
            context.HttpContext,
            new ReplicaExtractBounds(request.Replica.ReplicaId, request.Bounds.CurrentGen, plan.Resync.Target),
            downloadLayers,
            sinceByLayer,
            DeserializeReplicaScope(request.Replica.ScopeDefinition),
            ReplicaChangeSelection.All,
            returnIdsOnly: false,
            cancellationToken);
        return error is not null
            ? FailedSyncDownload(ResyncOf(request.Replica), error)
            : BuildSyncDownloadOutcome(extract!, plan, heldByLayer);
    }

    private static SyncDownloadOutcome FailedSyncDownload(ResyncProgress resync, IResult error) => new()
    {
        Edits = [],
        LayerServerGens = [],
        ThroughGeneration = 0,
        ExceededTransferLimit = false,
        StartsFullResync = false,
        NextResync = resync,
        Error = error
    };

    // A layer that was not downloaded keeps the generation the client holds, so the replica cursor cannot pass changes
    // that were never delivered. The start of a full resync makes the client discard every layer, so it holds nothing.
    private static SyncDownloadOutcome BuildSyncDownloadOutcome(
        ReplicaExtractResult extract,
        CompactionDownloadPlan plan,
        Dictionary<int, long> heldByLayer)
    {
        var reachedByLayer = heldByLayer.ToDictionary(
            static entry => entry.Key,
            entry => extract.ThroughByLayer.GetValueOrDefault(entry.Key, plan.StartsFullResync ? 0 : entry.Value));
        return new SyncDownloadOutcome
        {
            Edits = [.. extract.Layers.Select(static layer => layer.Changes)],
            LayerServerGens = ToLayerServerGenerations(reachedByLayer),
            ThroughGeneration = reachedByLayer.Values.Min(),
            ExceededTransferLimit = extract.ExceededTransferLimit,
            StartsFullResync = plan.StartsFullResync,
            NextResync = plan.Resync.AfterDelivering(extract.ThroughByLayer.Values)
        };
    }

    private static ReplicaInfoLayerServerGeneration[] ToLayerServerGenerations(
        IReadOnlyDictionary<int, long> generationByLayer)
        => [.. generationByLayer
            .OrderBy(static entry => entry.Key)
            .Select(static entry => new ReplicaInfoLayerServerGeneration
            {
                Id = entry.Key,
                ServerGen = entry.Value,
                ServerSibGen = entry.Value
            })];
}
