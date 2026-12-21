// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Core.Configuration;
using System.Collections.Immutable;
using Honua.Infrastructure.Licensing;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

// Behavior reference: Replication durability
// Uses IChangeTracker for monotonic generation counters and incremental delta extraction

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleExtractChanges(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.extractChanges");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid extractChanges request",
                [readError ?? "Invalid request body."]);
        }

        var replicaId = GetValueString(values, "replicaID");
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            // No replicaID: the serverGen-based change-tracking flow used by the GSR
            // SDK FeatureLayerCollection.extract_changes(). The caller supplies the
            // generation to extract from (serverGen/serverGens) and optionally a layers
            // filter; we return changes since that generation without requiring a
            // registered replica. Only available on sync/change-tracking-enabled services.
            return await HandleExtractChangesWithoutReplicaAsync(
                serviceId, context, service, snapshot, values, activity, cancellationToken);
        }

        activity?.SetTag("honua.replicaId", replicaId);

        var replica = await replicaStore.GetAsync(replicaId, cancellationToken);
        if (replica == null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Replica '{replicaId}' not found.");
        }

        if (!string.Equals(replica.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicaNotFound(context, replicaId);
        }

        if (!IsReplicaOwnerOrAdmin(context, replica.OwnerId))
        {
            return ReplicaNotFound(context, replicaId);
        }

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);

        if (!TryResolveReplicaLayersV2(context, service, snapshot, replica, replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return replicaLayerError ?? ReplicaNotFound(context, replicaId);
        }

        if (RefuseReassignedReplicaLayers(context, replica, replicaLayers) is { } reassignedLayerError)
        {
            return reassignedLayerError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var transportError = ValidateReplicaTransportParameters(context, values);
        if (transportError is not null)
        {
            return transportError;
        }

        if (!TryParseExtractChangeOptions(context, values, out var selection, out var returnIdsOnly, out var optionsError))
        {
            return optionsError!;
        }

        if (!TryParseLayerServerGens(values, out var layerServerGens, out var layerServerGensError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid layerServerGens parameter", [layerServerGensError!]);
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();
        var currentGen = await changeTracker.GetCurrentGenerationAsync(cancellationToken);

        // The replica's recorded cursor is the default lower bound. serverGens / layerServerGens override
        // it so a client can page a large backlog by generation window; the change feed
        // excludes the replica's own uploads either way, and the replica's stored scope always applies.
        if (!TryResolveExtractWindow(
                values,
                layerServerGens,
                [.. replicaLayers.Select(static layer => layer.PublicLayerId)],
                replica.LastSyncGeneration,
                currentGen,
                out var sinceByLayer,
                out var throughGeneration,
                out var windowError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid serverGen parameter", [windowError!]);
        }

        var fullResyncRequired = await ApplyCompactionResyncFloorAsync(changeTracker, sinceByLayer, cancellationToken);
        var (extract, extractError) = await DeliverExtractWindowAsync(
            context,
            fullResyncRequired ? null : replicaId,
            replicaLayers,
            sinceByLayer,
            throughGeneration,
            DeserializeReplicaScope(replica.ScopeDefinition),
            selection,
            returnIdsOnly,
            cancellationToken);
        if (extractError is not null)
        {
            return extractError;
        }

        var extractResponse = CreateExtractChangesResponse(replicaId, extract!, returnIdsOnly);
        return Results.Json(
            fullResyncRequired ? MarkFullResyncRequired(extractResponse) : extractResponse,
            FeatureServerJsonContext.Default.ExtractChangesResponse,
            contentType: "application/json");
    }

    private static async Task<(long[] InsertIds, long[] UpdateIds, long[] DeleteIds)> FilterChangesForReadAsync(
        HttpContext context,
        ReplicaLayerV2 layer,
        List<FeatureChange> changes,
        IFeatureReader featureReader,
        ReplicaLayerScope layerScope,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var candidateIds = changes
            .Where(change => change.Operation is FeatureChangeOperation.Insert or FeatureChangeOperation.Update)
            .Select(change => change.ObjectId)
            .Distinct()
            .ToArray();
        var visibleSet = await QueryReadableReplicaIdsAsync(featureReader, layer, layerScope, candidateIds, pageSize, cancellationToken)
            .ConfigureAwait(false);

        var rlsSource = context.RequestServices.GetService<IRowLevelSecurityFilterSource>();
        var hasVisibilityPolicy = !string.IsNullOrWhiteSpace(layer.Resource.PermanentFilter?.Expression) ||
                                  rlsSource is not null &&
                                  await rlsSource.ResolveAsync(layer.Resource, cancellationToken).ConfigureAwait(false) is not null;
        var isScoped = layerScope.SqlFilter is not null || layerScope.SpatialFilter is not null;
        if (!isScoped && !hasVisibilityPolicy)
        {
            // Every row is visible before and after each change, so the current state alone is exact.
            return ReplicaSecurity.FilterChangeIds(changes, visibleSet, suppressDeletes: false);
        }

        // With a scope or a visibility policy the delivery depends on whether the client could hold the row
        // before the change. The change log's pre-change image answers that: the scope and the
        // caller's current row visibility are evaluated against it through the same reader seam, so a
        // deleted row is re-authorised instead of withheld, and a row updated into the scope is an add.
        var preImageReader = featureReader as IPreChangeImageReader;
        List<FeatureChange> known = preImageReader is null
            ? []
            : changes
                .Where(static change => change.Operation != FeatureChangeOperation.Insert && change.PreImageChangeId is not null)
                .ToList();
        var classified = (InsertIds: Array.Empty<long>(), UpdateIds: Array.Empty<long>(), DeleteIds: Array.Empty<long>());
        var knownIds = new HashSet<long>();
        if (known.Count > 0)
        {
            var visibleBefore = await QueryReadablePreChangeIdsAsync(
                    preImageReader!, layer, layerScope, [.. known.Select(static change => change.PreImageChangeId!.Value)], pageSize, cancellationToken)
                .ConfigureAwait(false);
            classified = ReplicaSecurity.ClassifyWithPreChangeImage(known, visibleSet, visibleBefore);
            if (known.Count == changes.Count)
            {
                return classified;
            }

            knownIds = known.Select(static change => change.ObjectId).ToHashSet();
        }

        List<FeatureChange> remaining = knownIds.Count == 0
            ? changes
            : [.. changes.Where(change => !knownIds.Contains(change.ObjectId))];

        // Inserts, and changes recorded before pre-change images were captured, are judged from the current
        // state only. Without a prior image a deleted row cannot be re-authorised, so its delete is withheld
        // under a visibility policy.
        var filtered = ReplicaSecurity.FilterChangeIds(remaining, visibleSet, hasVisibilityPolicy);
        if (isScoped)
        {
            // An update that moved a row out of the replica scope leaves the client holding a row the scope no
            // longer covers, so it is delivered as a delete. Only rows the caller can still read qualify, so
            // nothing is disclosed that the caller's own query would not show. Without a prior image an update
            // to a row that was never in scope is reported the same way (a no-op delete for the client).
            var outOfScopeUpdateIds = remaining
                .Where(change => change.Operation == FeatureChangeOperation.Update && !visibleSet.Contains(change.ObjectId))
                .Select(change => change.ObjectId)
                .Distinct()
                .ToArray();
            if (outOfScopeUpdateIds.Length > 0)
            {
                var readable = await QueryReadableReplicaIdsAsync(
                        featureReader,
                        layer,
                        layerScope with { SqlFilter = null, SpatialFilter = null },
                        outOfScopeUpdateIds,
                        pageSize,
                        cancellationToken)
                    .ConfigureAwait(false);
                filtered = (filtered.InsertIds, filtered.UpdateIds, [.. filtered.DeleteIds, .. outOfScopeUpdateIds.Where(readable.Contains)]);
            }
        }

        return (
            [.. classified.InsertIds, .. filtered.InsertIds],
            [.. classified.UpdateIds, .. filtered.UpdateIds],
            [.. classified.DeleteIds, .. filtered.DeleteIds]);
    }

    private static async Task<HashSet<long>> QueryReadablePreChangeIdsAsync(
        IPreChangeImageReader reader,
        ReplicaLayerV2 layer,
        ReplicaLayerScope layerScope,
        long[] changeIds,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var readable = new HashSet<long>();
        foreach (var page in changeIds.Chunk(pageSize))
        {
            var visible = await reader.QueryPreChangeObjectIdsAsync(
                    layer.StorageLayerId,
                    CreateReplicaFeatureQuery(layer, layerScope) with
                    {
                        OutputSrid = null,
                        ExcludeAttributes = true
                    },
                    page,
                    cancellationToken)
                .ConfigureAwait(false);
            readable.UnionWith(visible);
        }

        return readable;
    }

    private static async Task<HashSet<long>> QueryReadableReplicaIdsAsync(
        IFeatureReader featureReader,
        ReplicaLayerV2 layer,
        ReplicaLayerScope layerScope,
        long[] objectIds,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var readable = new HashSet<long>();
        foreach (var page in objectIds.Chunk(pageSize))
        {
            var visible = await featureReader.QueryObjectIdsAsync(
                    layer.StorageLayerId,
                    CreateReplicaFeatureQuery(layer, layerScope) with
                    {
                        ObjectIds = ImmutableArray.Create(page),
                        Limit = page.Length,
                        OutputSrid = null,
                        ExcludeAttributes = true
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            readable.UnionWith(visible);
        }

        return readable;
    }

    private static async Task<IResult> HandleExtractChangesWithoutReplicaAsync(
        string serviceId,
        HttpContext context,
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        IReadOnlyDictionary<string, Microsoft.Extensions.Primitives.StringValues> values,
        System.Diagnostics.Activity? activity,
        CancellationToken cancellationToken)
    {
        // Layer access is enforced before the service-local Sync capability response so unauthorized
        // callers cannot learn service settings.
        if (!TryParseLayerServerGens(values, out var layerServerGens, out var layerServerGensError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid layerServerGens parameter", [layerServerGensError!]);
        }

        // GSR clients may name the layers only through layerServerGens.
        var layersParam = GetValueString(values, "layers");
        if (string.IsNullOrWhiteSpace(layersParam) && layerServerGens is not null)
        {
            layersParam = string.Join(',', layerServerGens.Keys.Order());
        }

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);
        if (!TryResolveReplicaLayerIdsV2(context, service, snapshot, replicaAccess, layersParam, out var requestedLayerIds, out var layerError))
        {
            return layerError ?? StandardErrorHelpers.CreateBadRequest(context,
                "Unable to resolve layers for extractChanges.");
        }

        var requestedIdSet = requestedLayerIds.ToHashSet();
        var extractLayers = ResolveServiceReplicaLayersV2(service, snapshot, context)
            .Where(layer => requestedIdSet.Contains(layer.PublicLayerId))
            .DistinctBy(layer => layer.PublicLayerId)
            .ToArray();

        if (extractLayers.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "No accessible layers to extract changes from for this service.");
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var transportError = ValidateReplicaTransportParameters(context, values);
        if (transportError is not null)
        {
            return transportError;
        }

        if (!TryParseExtractChangeOptions(context, values, out var selection, out var returnIdsOnly, out var optionsError))
        {
            return optionsError!;
        }

        var (scope, scopeError) = await TryParseReplicaScopeAsync(
            context, values, extractLayers, acceptReplicaSpatialReference: false, cancellationToken);
        if (scopeError is not null)
        {
            return scopeError;
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();
        var currentGen = await changeTracker.GetCurrentGenerationAsync(cancellationToken);

        // Without a generation the extract starts at 0, a first full extract.
        if (!TryResolveExtractWindow(
                values,
                layerServerGens,
                [.. extractLayers.Select(static layer => layer.PublicLayerId)],
                defaultSinceGeneration: 0,
                currentGen,
                out var sinceByLayer,
                out var throughGeneration,
                out var windowError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid serverGen parameter", [windowError!]);
        }

        var fullResyncRequired = await ApplyCompactionResyncFloorAsync(changeTracker, sinceByLayer, cancellationToken);
        activity?.SetTag("honua.extractChanges.sinceGen", sinceByLayer.Values.DefaultIfEmpty(0).Min());
        activity?.SetTag("honua.extractChanges.throughGen", throughGeneration);
        activity?.SetTag("honua.extractChanges.returnIdsOnly", returnIdsOnly);

        var (extract, extractError) = await DeliverExtractWindowAsync(
            context,
            replicaId: null,
            extractLayers,
            sinceByLayer,
            throughGeneration,
            scope,
            selection,
            returnIdsOnly,
            cancellationToken);
        if (extractError is not null)
        {
            return extractError;
        }

        // No replica: replicaID is omitted and the window is reported through serverGen/minServerGen/
        // maxServerGen and layerServerGens.
        var extractResponse = CreateExtractChangesResponse(null, extract!, returnIdsOnly);
        return Results.Json(
            fullResyncRequired ? MarkFullResyncRequired(extractResponse) : extractResponse,
            FeatureServerJsonContext.Default.ExtractChangesResponse,
            contentType: "application/json");
    }
}
