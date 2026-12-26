// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<(bool ResyncRequired, long CompactedThrough)> ApplyCompactionResyncFloorAsync(
        IChangeTracker changeTracker,
        Dictionary<int, long> sinceByLayer,
        CancellationToken cancellationToken)
    {
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (compactedThrough <= 0)
        {
            return (false, 0);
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

        return (resyncRequired, compactedThrough);
    }

    // Without a replicaID the server cannot persist resync progress, so returning a narrowed
    // cursor below compactedThrough causes the next stateless extractChanges call to reset back
    // to generation 0 forever.
    private static IResult? TryCreateUncontinuableStatelessResyncError(
        HttpContext context,
        long compactedThrough,
        ReplicaExtractResult extract)
    {
        if (compactedThrough <= 0 ||
            !extract.ExceededTransferLimit ||
            !extract.ThroughByLayer.Values.Any(through => through > 0 && through < compactedThrough))
        {
            return null;
        }

        var maxChangesPerLayer = Math.Max(1, EffectiveLimits.For(context.RequestServices).Replica.MaxChangesPerLayer);
        return StandardErrorHelpers.CreateBadRequest(
            context,
            $"A stateless extractChanges resync exceeds the per-layer limit ({maxChangesPerLayer} changes) before reaching the compaction floor (generation {compactedThrough}).",
            ["Without a replicaID, continuing from the returned serverGen would restart at generation 0. Register a replica with createReplica (syncModel=perReplica or perLayer) and pass its replicaID to page through the resync, narrow the extract with geometry or layerQueries, or raise Limits:Replica:MaxChangesPerLayer."]);
    }

    private static ExtractChangesResponse MarkFullResyncRequired(ExtractChangesResponse response)
    {
        response.FullResyncRequired = true;
        return response;
    }

    private readonly record struct ReplicaUploadBase(string ReplicaId, long? LowestGeneration);

    private static async Task<IResult?> CheckReplicaUploadCompactionAsync(
        HttpContext context,
        ReplicaUploadBase uploadBase,
        CancellationToken cancellationToken)
    {
        if (uploadBase.LowestGeneration is null)
        {
            return null;
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        if (uploadBase.LowestGeneration >= compactedThrough)
        {
            return null;
        }

        return StandardErrorHelpers.CreateConflict(
            context,
            $"Replica '{uploadBase.ReplicaId}' is behind the change-log compaction point ({compactedThrough}). Perform a full download resync before uploading edits.");
    }

    private readonly record struct ResyncProgress(long? Target, long? Origin)
    {
        // A resync ends when the client shows that it holds every layer up to the target, not when the last window
        // is sent, because that response can be lost.
        public ResyncProgress ForClientHolding(IReadOnlyCollection<long> heldGenerations)
            => Target is { } target && heldGenerations.All(held => held >= target) ? default : this;

        // An origin that is also a generation the client now holds cannot tell a repeated start from a continuation.
        public ResyncProgress AfterDelivering(IEnumerable<long> reachedGenerations)
            => Origin is { } origin && reachedGenerations.Contains(origin) ? this with { Origin = null } : this;

        public bool Continues(long heldGeneration) => heldGeneration < Target;
    }

    private readonly record struct CompactionDownloadPlan(ResyncProgress Resync)
    {
        public bool StartsFullResync { get; init; }
    }

    private sealed record CompactionWindowRequest
    {
        public required ResyncProgress Resync { get; init; }
        public required IReadOnlyCollection<long> HeldGenerations { get; init; }
        public required Dictionary<int, long> SinceByLayer { get; init; }
        public required long CurrentGeneration { get; init; }
    }

    private readonly record struct ReplicaResyncTransition(ReplicaState Replica, ResyncProgress Next);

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

    private static ResyncProgress ResyncOf(ReplicaState replica)
        => new(replica.ResyncTargetGeneration, replica.ResyncOriginGeneration);

    private static long? SmallestHeldGeneration(IEnumerable<long> generations)
        => generations.Where(static generation => generation > 0).Select(static generation => (long?)generation).Min();

    private static async Task<CompactionDownloadPlan> ResolveCompactedDownloadPlanAsync(
        IChangeTracker changeTracker,
        CompactionWindowRequest request,
        CancellationToken cancellationToken)
    {
        var resync = request.Resync.ForClientHolding(request.HeldGenerations);
        // A client that lost the first response of a full resync asks again from where it was before the resync.
        // Every layer counts, because that request can download a different one.
        var repeatsResyncStart = resync.Origin is { } origin && request.HeldGenerations.Contains(origin);
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken);
        var missesCompactedChanges = request.SinceByLayer.Values.Any(
            since => since > 0 && since < compactedThrough && !resync.Continues(since));
        if (!repeatsResyncStart && !missesCompactedChanges)
        {
            return new CompactionDownloadPlan(resync);
        }

        var heldBeforeStart = repeatsResyncStart ? resync.Origin : SmallestHeldGeneration(request.HeldGenerations);
        foreach (var layerId in request.SinceByLayer.Keys.ToArray())
        {
            request.SinceByLayer[layerId] = 0;
        }

        return new CompactionDownloadPlan(new ResyncProgress(request.CurrentGeneration, heldBeforeStart)) { StartsFullResync = true };
    }

    private static async Task<IResult?> RecordExtractResyncAsync(
        ExtractDeliveryContext services,
        ReplicaResyncTransition transition,
        CancellationToken cancellationToken)
    {
        if (transition.Next == ResyncOf(transition.Replica))
        {
            return null;
        }

        var recorded = await services.ReplicaStore.TrySetResyncTargetAsync(
            transition.Replica.ReplicaId,
            new ResyncTargetUpdate(transition.Replica.ResyncTargetGeneration, transition.Next.Target, transition.Next.Origin),
            cancellationToken).ConfigureAwait(false);
        return recorded
            ? null
            : StandardErrorHelpers.CreateConflict(
                services.HttpContext,
                $"Replica '{transition.Replica.ReplicaId}' was synchronized by a concurrent request. Repeat extractChanges with the same server generation.");
    }

    private static async Task<IResult?> RecordInitialReplicaCursorAsync(
        InitialCursorContext target,
        ReplicaDelivery delivery,
        CancellationToken cancellationToken)
    {
        var next = ResyncOf(target.Registered).ForClientHolding([delivery.ThroughGeneration]);
        if (delivery.ThroughGeneration == target.Registered.LastSyncGeneration &&
            next == ResyncOf(target.Registered))
        {
            return null;
        }

        var windowed = target.Registered with
        {
            LastSyncGeneration = delivery.ThroughGeneration,
            ResyncTargetGeneration = next.Target,
            ResyncOriginGeneration = next.Origin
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
            new CompactionWindowRequest
            {
                Resync = ResyncOf(request.Replica),
                HeldGenerations = request.SinceByLayer.Values,
                SinceByLayer = request.SinceByLayer,
                CurrentGeneration = request.CurrentGeneration,
            },
            cancellationToken);
        var returnIdsOnly = request.ReturnShape == ExtractReturnShape.IdsOnly;
        var (extract, extractError) = await DeliverExtractWindowAsync(
            services.HttpContext,
            new ReplicaExtractBounds(request.Replica.ReplicaId, request.ThroughGeneration, plan.Resync.Target),
            request.ReplicaLayers,
            request.SinceByLayer,
            DeserializeReplicaScope(request.Replica.ScopeDefinition),
            request.Selection,
            returnIdsOnly,
            cancellationToken);
        if (extractError is not null)
        {
            return extractError;
        }

        var transition = new ReplicaResyncTransition(request.Replica, plan.Resync.AfterDelivering(extract!.ThroughByLayer.Values));
        var resyncConflict = await RecordExtractResyncAsync(services, transition, cancellationToken);
        var response = CreateExtractChangesResponse(request.Replica.ReplicaId, extract, returnIdsOnly);
        return resyncConflict ?? Results.Json(
            plan.StartsFullResync ? MarkFullResyncRequired(response) : response,
            FeatureServerJsonContext.Default.ExtractChangesResponse,
            contentType: "application/json");
    }
}
