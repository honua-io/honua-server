// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // Compaction stops at every registered replica's cursor, so all changes after that cursor are still in the log
    // even when compaction ran before the replica was created.
    private readonly record struct CompactedHistory(long CompactedThrough, long? ReplicaCursor)
    {
        // A client rebuilding its copy also needs the edits it uploaded itself.
        public bool IsBehind(long sinceGeneration) => sinceGeneration < CompactedThrough;

        public bool Holds(long sinceGeneration)
            => sinceGeneration > 0 &&
               IsBehind(sinceGeneration) &&
               (ReplicaCursor is not { } cursor || sinceGeneration < cursor);
    }

    private static async Task<CompactedHistory> ReadCompactedHistoryAsync(
        IChangeTracker changeTracker,
        ReplicaState? replica,
        CancellationToken cancellationToken)
        => new(await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken), replica?.LastSyncGeneration);

    private static bool RestartLayersInCompactedHistory(Dictionary<int, long> sinceByLayer, CompactedHistory history)
    {
        var restarted = sinceByLayer.Where(layer => history.Holds(layer.Value)).Select(static layer => layer.Key).ToArray();
        foreach (var layerId in restarted)
        {
            sinceByLayer[layerId] = 0;
        }

        return restarted.Length > 0;
    }

    private static ExtractChangesResponse MarkFullResyncRequired(ExtractChangesResponse response)
    {
        response.FullResyncRequired = true;
        return response;
    }
}
