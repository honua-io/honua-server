// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<bool> ApplyCompactionResyncFloorAsync(
        IChangeTracker changeTracker,
        Dictionary<int, long> sinceByLayer,
        CancellationToken cancellationToken)
    {
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (compactedThrough <= 0)
        {
            return false;
        }

        var resyncRequired = false;
        foreach (var layerId in sinceByLayer.Keys.ToArray())
        {
            if (sinceByLayer[layerId] > 0 && sinceByLayer[layerId] < compactedThrough)
            {
                sinceByLayer[layerId] = 0;
                resyncRequired = true;
            }
        }

        return resyncRequired;
    }

    private static ExtractChangesResponse WithFullResyncFlag(
        ExtractChangesResponse response,
        bool fullResyncRequired)
    {
        if (fullResyncRequired)
        {
            response.FullResyncRequired = true;
        }

        return response;
    }

    private static async Task<IResult?> CheckReplicaUploadCompactionAsync(
        HttpContext context,
        ReplicaRecord replica,
        CancellationToken cancellationToken)
    {
        if (replica.LastSyncGeneration <= 0)
        {
            return null;
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (replica.LastSyncGeneration >= compactedThrough)
        {
            return null;
        }

        return StandardErrorHelpers.CreateConflict(
            context,
            $"Replica '{replica.ReplicaId}' is behind the change-log compaction point ({compactedThrough}). Perform a full download resync before uploading edits.");
    }

    private static async Task<(long SinceGen, bool FullResyncRequired)> ResolveCompactedDownloadStartAsync(
        IChangeTracker changeTracker,
        long requestedSinceGen,
        CancellationToken cancellationToken)
    {
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        return requestedSinceGen > 0 && requestedSinceGen < compactedThrough
            ? (0L, true)
            : (requestedSinceGen, false);
    }
}
