// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string DownloadDirection = "download";
    private const string UploadDirection = "upload";
    private const string BidirectionalDirection = "bidirectional";
    private const string NoSyncDirection = "none";

    private static readonly string[] SyncDirections = [DownloadDirection, UploadDirection, BidirectionalDirection];

    private sealed record ReplicaSyncDirections(IReadOnlySet<int> UploadLayerIds, IReadOnlySet<int> DownloadLayerIds)
    {
        public string Overall => (UploadLayerIds.Count > 0, DownloadLayerIds.Count > 0) switch
        {
            (true, true) => BidirectionalDirection,
            (true, false) => UploadDirection,
            (false, true) => DownloadDirection,
            _ => NoSyncDirection,
        };

        public bool Includes(int layerId) => UploadLayerIds.Contains(layerId) || DownloadLayerIds.Contains(layerId);
    }

    // An absent syncDirection means download; any other value must name a direction exactly, so a typo is refused rather than applied as an upload.
    internal static string? NormalizeSyncDirection(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? DownloadDirection : MatchSyncDirection(raw, SyncDirections);

    private static string? MatchSyncDirection(string? raw, IEnumerable<string> allowed)
        => allowed.FirstOrDefault(direction => direction.Equals(raw?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static (string? Direction, string? Error) ReadSyncLayerDirection(JsonElement entry)
    {
        if (!TryGetPropertyIgnoreCase(entry, "syncDirection", out var element))
        {
            return (null, null);
        }

        var direction = element.ValueKind == JsonValueKind.String
            ? MatchSyncDirection(element.GetString(), [.. SyncDirections, NoSyncDirection])
            : null;
        return direction is null
            ? (null, "syncLayers syncDirection must be 'download', 'upload', 'bidirectional', or 'none'.")
            : (direction, null);
    }

    // A layer without its own direction follows the request. When only layers name directions, the others are not synchronized.
    private static ReplicaSyncDirections ResolveSyncDirections(
        string? requestedDirection,
        IReadOnlyDictionary<int, string>? layerDirections,
        IReadOnlyCollection<int> layerIds)
    {
        var unlistedDirection = layerDirections is not null && string.IsNullOrWhiteSpace(requestedDirection)
            ? NoSyncDirection
            : NormalizeSyncDirection(requestedDirection) ?? NoSyncDirection;
        var directionByLayer = layerIds.Distinct().ToDictionary(
            static layerId => layerId,
            layerId => layerDirections?.GetValueOrDefault(layerId) ?? unlistedDirection);
        return new ReplicaSyncDirections(
            LayersMoving(directionByLayer, UploadDirection),
            LayersMoving(directionByLayer, DownloadDirection));
    }

    private static HashSet<int> LayersMoving(Dictionary<int, string> directionByLayer, string direction)
        => [.. directionByLayer
            .Where(entry => entry.Value == direction || entry.Value == BidirectionalDirection)
            .Select(static entry => entry.Key)];

    // A layer that the request neither synchronizes nor names a generation for would be reported at the replica
    // cursor, which can be behind what the client holds.
    private static ReplicaInfoLayerServerGeneration[] ReportedLayerGenerations(
        ReplicaInfoLayerServerGeneration[] layerGenerations,
        ReplicaSyncDirections directions,
        Dictionary<int, long>? syncLayerGens)
        => [.. layerGenerations.Where(
            layer => directions.Includes(layer.Id) || syncLayerGens?.ContainsKey(layer.Id) == true)];

    // A client that states generation 0 holds nothing to compare its edits with, so the replica cursor decides.
    private static ImmutableArray<ReplicaUploadLayerEdits> WithHeldGenerations(
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        Dictionary<int, long>? syncLayerGens,
        SyncDownloadBounds bounds)
    {
        var heldByLayer = ResolveHeldGenerations(
            [.. layerEdits.Select(static layer => layer.PublicLayerId).Distinct()], syncLayerGens, bounds);
        return [.. layerEdits.Select(layer => layer with
        {
            HeldGeneration = heldByLayer[layer.PublicLayerId] is > 0 and var held ? held : bounds.LastSyncGeneration
        })];
    }

    // A perReplica client holds one generation for all layers, so a download of some layers could never move it forward.
    private static string? DescribePartialDownload(ReplicaState replica, ReplicaSyncDirections directions, int[] layerIds)
        => directions.DownloadLayerIds.Count > 0
            && !layerIds.All(directions.DownloadLayerIds.Contains)
            && !string.Equals(replica.SyncModel, "perLayer", StringComparison.OrdinalIgnoreCase)
                ? "Only a replica with syncModel perLayer can download some of its layers. Use the same download direction for every layer."
                : null;

    private static string? DescribeEditsOutsideUpload(
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        ReplicaSyncDirections directions)
    {
        int[] refusedLayerIds = layerEdits.IsDefaultOrEmpty
            ? []
            : [.. layerEdits.Select(static layer => layer.PublicLayerId).Except(directions.UploadLayerIds)];
        return refusedLayerIds.Length == 0
            ? null
            : $"edits contains changes for layer {refusedLayerIds[0]}, whose syncDirection does not upload. Use 'upload' or 'bidirectional' for that layer, or omit its edits.";
    }
}
