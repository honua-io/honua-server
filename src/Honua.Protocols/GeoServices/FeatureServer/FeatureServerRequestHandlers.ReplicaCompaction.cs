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

    private enum CompactionDownloadMode
    {
        Incremental,
        ContinueResync,
        StartFullResync,
    }

    private enum DeliveryWindowState
    {
        Complete,
        MoreRemaining,
    }

    private readonly record struct CompactionDownloadPlan(
        CompactionDownloadMode Mode,
        long? ActiveResyncTarget)
    {
        public bool IsFullResyncStart => Mode == CompactionDownloadMode.StartFullResync;
        public bool IncludesOwnEdits => Mode != CompactionDownloadMode.Incremental;
    }

    private readonly record struct CompactionWindowRequest(
        long? ActiveResyncTarget,
        Dictionary<int, long> SinceByLayer,
        long CurrentGeneration);

    private readonly record struct ReplicaResyncTransition(ReplicaState Replica, long? NextTarget);

    private readonly record struct InitialCursorContext(
        HttpContext HttpContext,
        IReplicaStore ReplicaStore,
        ReplicaState Registered);

    private readonly record struct ExtractDeliveryContext(
        HttpContext HttpContext,
        IReplicaStore ReplicaStore,
        IChangeTracker ChangeTracker);

    private enum ExtractReturnShape
    {
        FullFeatures,
        IdsOnly,
    }

    private sealed record ExtractDeliveryRequest
    {
        public required ReplicaState Replica { get; init; }
        public required ReplicaLayerV2[] ReplicaLayers { get; init; }
        public required Dictionary<int, long> SinceByLayer { get; init; }
        public required long ThroughGeneration { get; init; }
        public required long CurrentGeneration { get; init; }
        public required ReplicaChangeSelection Selection { get; init; }
        public required ExtractReturnShape ReturnShape { get; init; }
    }

    private static async Task<CompactionDownloadPlan> ResolveCompactedDownloadPlanAsync(
        IChangeTracker changeTracker,
        CompactionWindowRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ActiveResyncTarget is { } target)
        {
            return new CompactionDownloadPlan(CompactionDownloadMode.ContinueResync, target);
        }

        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (compactedThrough <= 0 ||
            !request.SinceByLayer.Values.Any(since => since > 0 && since < compactedThrough))
        {
            return new CompactionDownloadPlan(CompactionDownloadMode.Incremental, ActiveResyncTarget: null);
        }

        foreach (var layerId in request.SinceByLayer.Keys.ToArray())
        {
            request.SinceByLayer[layerId] = 0;
        }

        return new CompactionDownloadPlan(CompactionDownloadMode.StartFullResync, request.CurrentGeneration);
    }

    private static long? NextResyncTarget(
        long? activeTarget,
        long reachedGeneration,
        DeliveryWindowState windowState)
    {
        if (activeTarget is null)
        {
            return null;
        }

        return reachedGeneration > activeTarget.Value ||
               (reachedGeneration >= activeTarget.Value && windowState == DeliveryWindowState.Complete)
            ? null
            : activeTarget;
    }

    private static async Task UpdateExtractResyncTargetAsync(
        IReplicaStore replicaStore,
        ReplicaResyncTransition transition,
        CancellationToken cancellationToken)
    {
        if (transition.NextTarget == transition.Replica.ResyncTargetGeneration)
        {
            return;
        }

        await replicaStore.TrySetResyncTargetAsync(
            transition.Replica.ReplicaId,
            new ResyncTargetUpdate(transition.Replica.ResyncTargetGeneration, transition.NextTarget),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult?> RecordInitialReplicaCursorAsync(
        InitialCursorContext target,
        ReplicaDelivery delivery,
        CancellationToken cancellationToken)
    {
        var windowState = delivery.ExceededTransferLimit ? DeliveryWindowState.MoreRemaining : DeliveryWindowState.Complete;
        var nextTarget = NextResyncTarget(
            target.Registered.ResyncTargetGeneration,
            delivery.ThroughGeneration,
            windowState);
        if (delivery.ThroughGeneration == target.Registered.LastSyncGeneration &&
            nextTarget == target.Registered.ResyncTargetGeneration)
        {
            return null;
        }

        var windowed = target.Registered with
        {
            LastSyncGeneration = delivery.ThroughGeneration,
            ResyncTargetGeneration = nextTarget
        };
        var cursorRecorded = await target.ReplicaStore.TrySetSyncStateAsync(
            windowed,
            target.Registered.LastSyncGeneration,
            target.Registered.UploadBaseGeneration,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return cursorRecorded
            ? null
            : StandardErrorHelpers.CreateConflict(
                target.HttpContext,
                $"Replica '{target.Registered.ReplicaId}' was synchronized by a concurrent request before its initial data was recorded. Synchronize it from generation 0.");
    }

    private static async Task<IResult> ExecuteReplicaExtractAsync(
        ExtractDeliveryContext services,
        ExtractDeliveryRequest request,
        CancellationToken cancellationToken)
    {
        var plan = await ResolveCompactedDownloadPlanAsync(
            services.ChangeTracker,
            new CompactionWindowRequest(request.Replica.ResyncTargetGeneration, request.SinceByLayer, request.CurrentGeneration),
            cancellationToken);
        var returnIdsOnly = request.ReturnShape == ExtractReturnShape.IdsOnly;
        var (extract, extractError) = await DeliverExtractWindowAsync(
            services.HttpContext,
            plan.IncludesOwnEdits ? null : request.Replica.ReplicaId,
            request.ReplicaLayers,
            request.SinceByLayer,
            request.ThroughGeneration,
            DeserializeReplicaScope(request.Replica.ScopeDefinition),
            request.Selection,
            returnIdsOnly,
            cancellationToken);
        if (extractError is not null)
        {
            return extractError;
        }

        var reached = extract!.ThroughByLayer.Values.DefaultIfEmpty(request.ThroughGeneration).Min();
        var windowState = extract.ExceededTransferLimit ? DeliveryWindowState.MoreRemaining : DeliveryWindowState.Complete;
        var nextTarget = NextResyncTarget(plan.ActiveResyncTarget, reached, windowState);
        await UpdateExtractResyncTargetAsync(
            services.ReplicaStore,
            new ReplicaResyncTransition(request.Replica, nextTarget),
            cancellationToken);

        var response = CreateExtractChangesResponse(request.Replica.ReplicaId, extract, returnIdsOnly);
        return Results.Json(
            plan.IsFullResyncStart ? MarkFullResyncRequired(response) : response,
            FeatureServerJsonContext.Default.ExtractChangesResponse,
            contentType: "application/json");
    }
}
