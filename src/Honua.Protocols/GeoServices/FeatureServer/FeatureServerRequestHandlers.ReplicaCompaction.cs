// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Infrastructure.Models;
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

    private static ExtractChangesResponse MarkFullResyncRequired(ExtractChangesResponse response)
    {
        response.FullResyncRequired = true;
        return response;
    }

    private static async Task<IResult?> CheckReplicaUploadCompactionAsync(
        HttpContext context,
        ReplicaState replica,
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

    private readonly record struct CompactionDownloadPlan(
        bool FullResyncRequired,
        bool IncludeOwnEdits,
        long? ActiveResyncTarget);

    private readonly record struct CompactionWindowRequest(
        long? ActiveResyncTarget,
        Dictionary<int, long> SinceByLayer,
        long CurrentGeneration);

    private static async Task<CompactionDownloadPlan> ResolveCompactedDownloadPlanAsync(
        IChangeTracker changeTracker,
        CompactionWindowRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ActiveResyncTarget is { } target)
        {
            return new CompactionDownloadPlan(
                FullResyncRequired: false,
                IncludeOwnEdits: true,
                ActiveResyncTarget: target);
        }

        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (compactedThrough <= 0 ||
            !request.SinceByLayer.Values.Any(since => since > 0 && since < compactedThrough))
        {
            return new CompactionDownloadPlan(
                FullResyncRequired: false,
                IncludeOwnEdits: false,
                ActiveResyncTarget: null);
        }

        foreach (var layerId in request.SinceByLayer.Keys.ToArray())
        {
            request.SinceByLayer[layerId] = 0;
        }

        return new CompactionDownloadPlan(
            FullResyncRequired: true,
            IncludeOwnEdits: true,
            ActiveResyncTarget: request.CurrentGeneration);
    }

    private static long? NextResyncTarget(long? activeTarget, long reachedGeneration, bool exceededTransferLimit)
    {
        if (activeTarget is null)
        {
            return null;
        }

        return reachedGeneration > activeTarget.Value ||
               (reachedGeneration >= activeTarget.Value && !exceededTransferLimit)
            ? null
            : activeTarget;
    }

    private static async Task UpdateExtractResyncTargetAsync(
        IReplicaStore replicaStore,
        ReplicaState replica,
        long? nextTarget,
        CancellationToken cancellationToken)
    {
        if (nextTarget == replica.ResyncTargetGeneration)
        {
            return;
        }

        await replicaStore.TrySetResyncTargetAsync(
            replica.ReplicaId,
            new ResyncTargetUpdate(replica.ResyncTargetGeneration, nextTarget),
            cancellationToken).ConfigureAwait(false);
    }
}
