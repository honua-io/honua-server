// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // Compaction never passes a registered replica's cursor. A cursor below the compacted history therefore belongs to
    // a replica created after compaction and still in its first download, and nothing it was sent has been compacted.
    private readonly record struct CompactedHistory(long CompactedThrough, long? ReplicaCursor)
    {
        public bool Covers(long sinceGeneration)
            => sinceGeneration > 0 &&
               sinceGeneration < CompactedThrough &&
               !(ReplicaCursor < CompactedThrough);
    }

    private static async Task<CompactedHistory> ReadCompactedHistoryAsync(
        IChangeTracker changeTracker,
        ReplicaState? replica,
        CancellationToken cancellationToken)
        => new(await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken), replica?.LastSyncGeneration);

    private static bool RestartLayersInCompactedHistory(Dictionary<int, long> sinceByLayer, CompactedHistory history)
    {
        var restarted = sinceByLayer.Where(layer => history.Covers(layer.Value)).Select(static layer => layer.Key).ToArray();
        foreach (var layerId in restarted)
        {
            sinceByLayer[layerId] = 0;
        }

        return restarted.Length > 0;
    }

    private readonly record struct FirstDownload(ReplicaState Registered, long CompactedBeforeRegistration);

    // Registration protects the history up to the current generation only from there on, so a compaction that ran before
    // the smaller first window was recorded can have removed changes the replica still needs.
    private static async Task<IResult?> RecordFirstWindowAsync(HttpContext context, FirstDownload download, long deliveredThrough)
    {
        var registered = download.Registered;
        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();
        if (!await replicaStore.TrySetSyncStateAsync(
                registered with { LastSyncGeneration = deliveredThrough },
                registered.LastSyncGeneration,
                registered.UploadBaseGeneration,
                context.RequestAborted))
        {
            return StandardErrorHelpers.CreateConflict(
                context,
                $"Replica '{registered.ReplicaId}' was synchronized by a concurrent request before its initial data was recorded. Synchronize it from generation 0.");
        }

        var compactedThrough = await context.RequestServices.GetRequiredService<IChangeTracker>()
            .GetCompactedThroughAfterRunningCompactionAsync(context.RequestAborted);
        if (compactedThrough == download.CompactedBeforeRegistration)
        {
            return null;
        }

        await replicaStore.RemoveAsync(registered.ReplicaId, CancellationToken.None);
        return StandardErrorHelpers.CreateConflict(
            context, "The change history was compacted while the replica was being created. Create the replica again.");
    }

    private static ExtractChangesResponse MarkFullResyncRequired(ExtractChangesResponse response)
    {
        response.FullResyncRequired = true;
        return response;
    }
}
