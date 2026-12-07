// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

// A replica addresses its layers by public index. Keeping the storage layer behind each index lets a
// sync refuse an index that now resolves to another layer instead of applying edits to the wrong table.
internal static partial class FeatureServerEndpoints
{
    private static int[] BindReplicaStorageLayers(int[] layerIds, ReplicaLayerV2[] layers)
        => [.. layerIds.Select(layerId => layers.First(layer => layer.PublicLayerId == layerId).StorageLayerId)];

    private static IResult? RefuseReassignedReplicaLayers(
        HttpContext context,
        ReplicaState replica,
        ReplicaLayerV2[] layers)
    {
        var reassigned = layers.FirstOrDefault(layer => WasReassigned(replica, layer));
        return reassigned is null
            ? null
            : StandardErrorHelpers.CreateConflict(
                context,
                $"Layer {reassigned.PublicLayerId} now refers to a different layer than when replica '{replica.ReplicaId}' was created. Unregister the replica and create a new one.");
    }

    private static bool WasReassigned(ReplicaState replica, ReplicaLayerV2 layer)
    {
        if (replica.StorageLayerIds is not { } storageLayerIds)
        {
            return false;
        }

        var position = Array.IndexOf(replica.LayerIds, layer.PublicLayerId);
        return position >= 0 && position < storageLayerIds.Length && storageLayerIds[position] != layer.StorageLayerId;
    }
}
