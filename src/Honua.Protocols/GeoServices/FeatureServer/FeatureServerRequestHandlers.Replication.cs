// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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
    private static IResult? RequireOfflineSyncEntitlement(HttpContext context)
        => LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.FieldOpsOfflineSyncKey,
            "GeoServices offline sync");

    // A service that does not advertise Sync cannot accept replica lifecycle calls, or clients would be unable to discover or reconcile that state.
    private static IResult? RequireServiceSyncCapability(
        HttpContext context,
        MetadataV2Service service)
        => ServiceSupportsSyncV2(service)
            ? null
            : StandardErrorHelpers.CreateBadRequest(
                context,
                "Offline sync is not enabled for this service.",
                ["The FeatureServer service must declare the Sync capability before replica operations can be used."]);

    // The whole upload is limit-checked before the sync pipeline because manual review can persist conflicts without ever calling the edits handler, and the shared policy counts adds, updates, and deletes separately.
    internal static string? ValidateUploadEditLimits(
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        EditLimits editLimits)
    {
        var uploadedEditCount = layerEdits
            .Where(layer => !layer.Edits.IsDefault)
            .Sum(layer => layer.Edits.Length);

        if (uploadedEditCount > editLimits.MaxEditsPerTransaction)
        {
            return $"Uploaded replica edits exceed the maximum of {editLimits.MaxEditsPerTransaction} edits per transaction.";
        }

        foreach (var layer in layerEdits.Where(layer => !layer.Edits.IsDefault))
        {
            var adds = 0;
            var updates = 0;
            var deletes = 0;
            foreach (var edit in layer.Edits)
            {
                switch (edit.Kind)
                {
                    case FeatureEditOperationKind.Create:
                        adds++;
                        break;
                    case FeatureEditOperationKind.Update:
                        updates++;
                        break;
                    default:
                        deletes++;
                        break;
                }
            }

            if (EditLimitPolicy.Evaluate(new EditCounts(adds, updates, deletes), editLimits) is
                { Kind: EditLimitViolationKind.FeaturesPerOperation })
            {
                return $"Uploaded replica edits exceed the maximum of {editLimits.MaxFeaturesPerEdit} features per operation.";
            }
        }

        return null;
    }

    // Replica writes on DuckDB and MySQL or MariaDB return 501 because their persistence is a no-op, so a silent sync would not be durable.
    private static IResult? RequireReplicaPersistenceSupport(HttpContext context)
    {
        var replicaRepository = context.RequestServices.GetRequiredService<IReplicaRepository>();
        if (replicaRepository.SupportsReplicaPersistence)
        {
            return null;
        }

        return StandardErrorHelpers.CreateNotImplemented(
            context,
            "Offline replica synchronization is not supported by this service's data store.",
            ["The active feature provider is read-only and cannot durably persist replicas. createReplica, synchronizeReplica, and unRegisterReplica require a Postgres-backed service."]);
    }

    private static async Task<IResult> HandleReplicas(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.replicas");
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

        if (!TryValidateOutputFormat(
                context.Request.Query["f"],
                JsonOnlyFormats,
                out _,
                out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError!);
        }

        if (!TryParseReplicaBooleanQuery(context, "returnLastSyncDate", out var returnLastSyncDate, out var boolError))
        {
            return boolError!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var serviceLayers = ResolveServiceReplicaLayersV2(service, snapshot, context);
        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            serviceLayers.Select(layer => layer.Resource),
            service,
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(serviceLayers.Select(layer => layer.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var accessibleLayerIds = serviceLayers
            .Where(layer => access.IsAccessible(layer.Resource))
            .Select(layer => layer.PublicLayerId)
            .ToHashSet();

        // Serve /replicas from the live registry (IReplicaStore) rather than a lagging cached snapshot, so
        // the enumeration reflects createReplica / unRegisterReplica immediately.
        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();
        var replicas = await ReplicasOf(serviceValidationResult.Service!, context).ListAsync(
            address => replicaStore.ListByServiceAsync(address, cancellationToken),
            static replica => replica.ServiceId,
            cancellationToken).ConfigureAwait(false);

        var response = replicas
            .Where(record => IsReplicaOwnerOrAdmin(context, record.OwnerId))
            .Where(record => record.LayerIds.Length > 0 && record.LayerIds.All(accessibleLayerIds.Contains))
            .Select(record => new ReplicaSummary
            {
                ReplicaName = record.ReplicaName,
                ReplicaId = record.ReplicaId,
                LastSyncDate = returnLastSyncDate ? record.LastSyncTime.ToUnixTimeMilliseconds() : null
            })
            .ToArray();

        return Results.Json(response, FeatureServerJsonContext.Default.ReplicaSummaryArray, contentType: "application/json");
    }

    private static async Task<IResult> HandleReplicaInfo(
        string serviceId,
        string replicaId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.replicaInfo");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag("honua.replicaId", replicaId);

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

        if (!TryValidateOutputFormat(
                context.Request.Query["f"],
                JsonOnlyFormats,
                out _,
                out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError!);
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var replicaRepository = context.RequestServices.GetRequiredService<IReplicaRepository>();
        var record = await replicaRepository.GetAsync(replicaId, cancellationToken).ConfigureAwait(false);
        if (record == null || !await ReplicasOf(service, context).IncludeAsync(record.Value.ServiceId, cancellationToken).ConfigureAwait(false))
        {
            return ReplicaNotFound(context, replicaId);
        }

        // Snapshot the resolved value once: the record is a nullable struct, and reading
        // it back through `record.Value` inside the closure below defeats the null guard
        // above from a static-analysis standpoint even though it is provably non-null here.
        var replicaRecord = record.Value;
        if (!IsReplicaOwnerOrAdmin(context, replicaRecord.OwnerId))
        {
            return ReplicaNotFound(context, replicaId);
        }

        var replica = ToReplicaState(replicaRecord);
        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);
        if (!TryResolveReplicaLayersV2(context, service, snapshot, replica, replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return replicaLayerError ?? ReplicaNotFound(context, replicaId);
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        // An array, not a JSON-encoded string: clients index layerServerGens[i].serverGen.
        var layerServerGens = replicaRecord.SyncModel.Equals("perLayer", StringComparison.OrdinalIgnoreCase)
            ? replicaRecord.LayerIds
                .Distinct()
                .Select(id => new ReplicaInfoLayerServerGeneration
                {
                    Id = id,
                    ServerGen = replicaRecord.LastSyncGeneration,
                    ServerSibGen = replicaRecord.LastSyncGeneration
                })
                .ToArray()
            : null;

        var response = new ReplicaInfoResponse
        {
            ReplicaName = replicaRecord.ReplicaName,
            ReplicaId = replicaRecord.ReplicaId,
            SyncModel = replicaRecord.SyncModel,
            ReplicaServerGen = replicaRecord.SyncModel.Equals("perReplica", StringComparison.OrdinalIgnoreCase)
                ? replicaRecord.LastSyncGeneration
                : null,
            LayerServerGens = layerServerGens,
            CreationDate = replicaRecord.CreatedAt.ToUnixTimeMilliseconds(),
            LastSyncDate = replicaRecord.LastSyncTime.ToUnixTimeMilliseconds(),
            Layers = BuildReplicaInfoLayers(replicaLayers, DeserializeReplicaScope(replicaRecord.ScopeDefinition))
        };

        return Results.Json(response, FeatureServerJsonContext.Default.ReplicaInfoResponse, contentType: "application/json");
    }

    private static async Task<IResult> HandleCreateReplica(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.createReplica");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var unsupportedBackend = RequireReplicaPersistenceSupport(context);
        if (unsupportedBackend is not null)
        {
            return unsupportedBackend;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var writeAccessError = await RequireAnyServiceResourceWriteAccessBeforeBodyAsync(
            context,
            service,
            snapshot,
            cancellationToken);
        if (writeAccessError != null)
        {
            return writeAccessError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        if (string.IsNullOrWhiteSpace(ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User)))
        {
            return StandardErrorHelpers.CreateForbidden(
                context,
                "An authenticated identity is required to create a replica.");
        }

        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid createReplica request",
                [readError ?? "Invalid request body."]);
        }

        const int maxReplicaNameLength = 256;
        var replicaName = GetValueString(values, "replicaName");
        if (string.IsNullOrWhiteSpace(replicaName))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "replicaName parameter is required");
        }

        if (replicaName.EnumerateRunes().Skip(maxReplicaNameLength).Any())
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"replicaName must not exceed {maxReplicaNameLength} characters.");
        }

        var layersParam = GetValueString(values, "layers");

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Write, cancellationToken).ConfigureAwait(false);
        if (!TryResolveReplicaLayerIdsV2(
                context,
                service,
                snapshot,
                replicaAccess,
                layersParam,
                out var layerIds,
                out var layerError))
        {
            return layerError ?? StandardErrorHelpers.CreateBadRequest(
                context,
                "layers parameter contains one or more invalid layer IDs for this service.");
        }

        var createLayers = ResolveServiceReplicaLayersV2(service, snapshot, context)
            .Where(layer => layerIds.Contains(layer.PublicLayerId))
            .ToArray();
        var createRbacError = await RequireReplicaWriteAccessV2Async(
            context,
            service,
            createLayers,
            cancellationToken);
        if (createRbacError != null)
        {
            return createRbacError;
        }

        // The response carries the replica data, so write access alone is not enough: every
        // selected layer also needs Query access, the gate extractChanges applies. A write-only credential
        // must not bulk-read a layer it may not query.
        var queryAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);
        if (RequireAccessToEach(queryAccess, createLayers) is { } queryAccessError)
        {
            return queryAccessError;
        }

        // Every createReplica parameter is honored or rejected; none is silently dropped.
        // syncModel is validated instead of stored verbatim: an arbitrary persisted value would make the
        // replica info resource omit both replicaServerGen and layerServerGens.
        if (!TryNormalizeReplicaSyncModel(GetValueString(values, "syncModel"), out var syncModel))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid syncModel parameter",
                ["syncModel must be perReplica, perLayer or none."]);
        }

        var transportError = ValidateReplicaTransportParameters(context, values, unsupportedDataFormatUsesHttpStatus: true);
        if (transportError is not null)
        {
            return transportError;
        }

        var replicaOptionsError = ValidateReplicaOptions(context, values);
        if (replicaOptionsError is not null)
        {
            return replicaOptionsError;
        }

        var (scope, scopeError) = await TryParseReplicaScopeAsync(
            context, values, createLayers, acceptReplicaSpatialReference: true, cancellationToken);
        if (scopeError is not null)
        {
            return scopeError;
        }

        var now = DateTimeOffset.UtcNow;

        // syncModel=none is a GSR snapshot: the scoped data is returned and nothing is registered.
        // Otherwise the replica is registered first, at the committed generation its data is read
        // through, so the data and the replica cursor describe the same point in the change log.
        ReplicaState? registered = null;
        long dataGeneration;
        if (syncModel == ReplicaSyncModelNone)
        {
            dataGeneration = await context.RequestServices.GetRequiredService<IChangeTracker>()
                .GetCurrentGenerationAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var record = new ReplicaState(
                Guid.NewGuid().ToString("N"),
                replicaName,
                serviceId,
                syncModel,
                layerIds,
                now,
                ResolveReplicaOwner(context))
            {
                ScopeDefinition = SerializeReplicaScope(scope),
                StorageLayerIds = BindReplicaStorageLayers(layerIds, createLayers)
            };
            registered = await replicaStore.RegisterForInitialDownloadAsync(
                record,
                cancellationToken: cancellationToken);
            dataGeneration = registered.ResyncTargetGeneration ?? registered.LastSyncGeneration;
        }

        // The replica data is the scoped change log from generation 0 through the registered generation
        // (every current row as an add), bounded per layer by Limits:Replica:MaxChangesPerLayer. A larger
        // scope is not rejected: the replica cursor is set to the generation the data reached and the
        // remainder arrives through synchronizeReplica downloads.
        ReplicaDelivery? delivery;
        IResult? deliveryError;
        try
        {
            (delivery, deliveryError) = await AssembleReplicaDeliveryAsync(
                context,
                recipientReplicaId: null,
                sinceGeneration: 0,
                dataGeneration,
                createLayers,
                scope,
                ReplicaChangeSelection.All,
                returnIdsOnly: false,
                cancellationToken);

            if (deliveryError is not null || delivery!.ExceededTransferLimit && registered is null)
            {
                if (registered is not null)
                {
                    await replicaStore.RemoveAsync(registered.ReplicaId, CancellationToken.None).ConfigureAwait(false);
                }

                return deliveryError ?? StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"The replica scope holds more than {context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Replica.MaxChangesPerLayer} changes in a layer.",
                    ["A syncModel=none snapshot cannot be continued. Register the replica (syncModel=perReplica or perLayer) and continue with synchronizeReplica downloads, narrow it with geometry or layerQueries, or raise Limits:Replica:MaxChangesPerLayer."]);
            }

            if (registered is not null &&
                await RecordInitialReplicaCursorAsync(
                    new InitialCursorContext(context, replicaStore, registered),
                    delivery!,
                    cancellationToken) is { } cursorConflict)
            {
                return cursorConflict;
            }
        }
        catch (Exception) when (registered is not null)
        {
            // The registration is committed but this request failed before returning its replica ID, so
            // the caller could never unregister it: remove it instead of leaving an orphan holding compaction.
            await replicaStore.RemoveAsync(registered.ReplicaId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var data = delivery!;

        var isPerLayer = string.Equals(syncModel, "perLayer", StringComparison.OrdinalIgnoreCase);
        var response = new CreateReplicaResponse
        {
            ReplicaId = registered?.ReplicaId,
            ReplicaName = replicaName,
            SyncModel = syncModel,
            ServerGen = isPerLayer ? null : data.ThroughGeneration,
            Layers = [.. data.Layers.Select(layer => new ReplicaLayerInfo
            {
                Id = layer.Changes.Id,
                ServerGen = data.ThroughGeneration,
                Features = layer.Changes.AddFeatures ?? []
            })],
            CreationDate = now.ToUnixTimeMilliseconds(),
            TransportType = ReplicaEmbeddedTransportType,
            ResponseType = "esriReplicaResponseTypeData",
            LayerServerGens = isPerLayer ? BuildLayerServerGens(layerIds, data.ThroughGeneration) : null,
            ExceededTransferLimit = data.ExceededTransferLimit ? true : null
        };

        return Results.Json(response, FeatureServerJsonContext.Default.CreateReplicaResponse, contentType: "application/json");
    }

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

        if (!await ReplicasOf(service, context).IncludeAsync(replica.ServiceId, cancellationToken).ConfigureAwait(false))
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

        return await ExecuteReplicaExtractAsync(
            new ExtractDeliveryContext(context, replicaStore, changeTracker),
            new ExtractDeliveryRequest
            {
                Replica = replica,
                ReplicaLayers = replicaLayers,
                SinceByLayer = sinceByLayer,
                ThroughGeneration = throughGeneration,
                CurrentGeneration = currentGen,
                Selection = selection,
                ReturnShape = returnIdsOnly ? ExtractReturnShape.IdsOnly : ExtractReturnShape.FullFeatures
            },
            cancellationToken);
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
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
        var candidateIds = changes
            .Where(change => change.Operation is FeatureChangeOperation.Insert or FeatureChangeOperation.Update)
            .Select(change => change.ObjectId)
            .Distinct()
            .ToArray();
        var visibleSet = await QueryReadableReplicaIdsAsync(featureReader, layer, layerScope, candidateIds, pageSize, cancellationToken)
            .ConfigureAwait(false);

        var rlsSource = context.RequestServices.GetService<IRowLevelSecurityFilterSource>();
        var hasVisibilityPolicy = !string.IsNullOrWhiteSpace(layer.Resource.PermanentFilter?.Expression) ||
                                  !string.IsNullOrWhiteSpace(layer.Publication.PermanentFilter?.Expression) ||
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

    [RequiresPublishedLayerScope]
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

    [RequiresPublishedLayerScope]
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

        var (fullResyncRequired, compactedThrough) = await ApplyCompactionResyncFloorAsync(changeTracker, sinceByLayer, cancellationToken);
        activity?.SetTag("honua.extractChanges.sinceGen", sinceByLayer.Values.DefaultIfEmpty(0).Min());
        activity?.SetTag("honua.extractChanges.throughGen", throughGeneration);
        activity?.SetTag("honua.extractChanges.returnIdsOnly", returnIdsOnly);

        var (extract, extractError) = await DeliverExtractWindowAsync(
            context,
            new ReplicaExtractBounds(ReplicaId: null, throughGeneration, ResyncTarget: null),
            extractLayers,
            sinceByLayer,
            scope,
            selection,
            returnIdsOnly,
            cancellationToken);
        if (extractError is not null)
        {
            return extractError;
        }

        if (TryCreateUncontinuableStatelessResyncError(context, compactedThrough, extract!) is { } resyncLimitError)
        {
            return resyncLimitError;
        }

        // No replica: replicaID is omitted and the window is reported through serverGen/minServerGen/
        // maxServerGen and layerServerGens.
        var extractResponse = CreateExtractChangesResponse(null, extract!, returnIdsOnly);
        return Results.Json(
            fullResyncRequired ? MarkFullResyncRequired(extractResponse) : extractResponse,
            FeatureServerJsonContext.Default.ExtractChangesResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleSynchronizeReplica(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.synchronizeReplica");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var unsupportedBackend = RequireReplicaPersistenceSupport(context);
        if (unsupportedBackend is not null)
        {
            return unsupportedBackend;
        }

        // An upload commits layer by layer, so the shorter query timeout must not cut it off between layers.
        var cancellationToken = GeoServicesRequestValueHelpers.GetRequestTimeoutCancellationToken(context);
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var writeAccessError = await RequireAnyServiceResourceWriteAccessBeforeBodyAsync(
            context,
            service,
            snapshot,
            cancellationToken);
        if (writeAccessError != null)
        {
            return writeAccessError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid synchronizeReplica request",
                [readError ?? "Invalid request body."]);
        }

        var replicaId = GetValueString(values, "replicaID");
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "replicaID parameter is required");
        }

        activity?.SetTag("honua.replicaId", replicaId);

        var replica = await replicaStore.GetAsync(replicaId, cancellationToken);
        if (replica == null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Replica '{replicaId}' not found.");
        }

        if (!await ReplicasOf(service, context).IncludeAsync(replica.ServiceId, cancellationToken).ConfigureAwait(false))
        {
            return ReplicaNotFound(context, replicaId);
        }

        if (!IsReplicaOwnerOrAdmin(context, replica.OwnerId))
        {
            return ReplicaNotFound(context, replicaId);
        }

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Write, cancellationToken).ConfigureAwait(false);

        if (!TryResolveReplicaLayersV2(context, service, snapshot, replica, replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return replicaLayerError ?? ReplicaNotFound(context, replicaId);
        }

        if (RefuseReassignedReplicaLayers(context, replica, replicaLayers) is { } reassignedLayerError)
        {
            return reassignedLayerError;
        }

        var synchronizeRbacError = await RequireReplicaWriteAccessV2Async(
            context,
            service,
            replicaLayers,
            cancellationToken);
        if (synchronizeRbacError != null)
        {
            return synchronizeRbacError;
        }

        var requestedDirection = GetValueString(values, "syncDirection");
        if (NormalizeSyncDirection(requestedDirection) is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid syncDirection parameter. Allowed values are 'download', 'upload', or 'bidirectional'.");
        }

        int[] publicLayerIds = [.. replicaLayers.Select(static layer => layer.PublicLayerId)];
        var parsedSyncLayers = ParseSyncLayers(values, publicLayerIds);
        if (parsedSyncLayers.Error is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid syncLayers parameter",
                [parsedSyncLayers.Error]);
        }
        var syncLayerGens = parsedSyncLayers.LayerServerGens;
        var directions = ResolveSyncDirections(requestedDirection, parsedSyncLayers.LayerDirections, publicLayerIds);
        var syncDirection = directions.Overall;
        if (DescribePartialDownload(replica, directions, publicLayerIds) is { } partialDownloadError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid syncLayers parameter", [partialDownloadError]);
        }

        var editsJson = GetValueString(values, "edits");
        var isDownloadDirection = directions.DownloadLayerIds.Count > 0;

        // A download returns feature data, so it needs Query access on every layer it delivers, as extractChanges
        // and createReplica do; write access alone must not read the layers.
        if (isDownloadDirection)
        {
            var queryAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);
            var downloadedLayers = replicaLayers.Where(layer => directions.DownloadLayerIds.Contains(layer.PublicLayerId));
            if (RequireAccessToEach(queryAccess, downloadedLayers) is { } queryAccessError)
            {
                return queryAccessError;
            }
        }

        // GSR sync protocol: the client echoes the server generation it actually
        // received (replicaServerGen, from the preceding extractChanges serverGen).
        // Honoring it prevents the download cursor from jumping over edits committed
        // between the client's extractChanges call and this acknowledgment, which
        // would silently never be delivered to the replica.
        var (acknowledgedServerGen, serverGenError) = ReadAcknowledgedServerGen(values);
        if (serverGenError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, serverGenError);
        }

        // Defaults to true so a client that omits rollbackOnFailure gets atomic per-layer apply;
        // best-effort per-row apply is opt-in via explicit rollbackOnFailure=false.
        if (!TryParseBoolValue(values, "rollbackOnFailure", true, out var rollbackOnFailure, out var rollbackError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid rollbackOnFailure parameter",
                [rollbackError ?? "rollbackOnFailure must be a boolean value."]);
        }

        // GSR sync parameter: returnIdsForAdds=true returns the object ids and global ids the server
        // assigned to uploaded adds, so the client can map its local rows to the created rows.
        if (!TryParseBoolValue(values, "returnIdsForAdds", false, out var returnIdsForAdds, out var returnIdsForAddsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid returnIdsForAdds parameter",
                [returnIdsForAddsError ?? "returnIdsForAdds must be a boolean value."]);
        }

        // Honua extension parameter: conflictHandling selects what happens to an uploaded edit
        // that collides with a concurrent server edit. `lastWriteWins` (the default, and the historical
        // behavior) still commits the client edit and records the conflict as advisory review evidence;
        // `manualReview` withholds the conflicting edit so the durable conflict record is the only
        // carrier of the client intent until an operator resolves it. Both modes require a provider that
        // can persist conflicts; without one the canonical sync service falls back to last-write-wins.
        var (lastWriteWins, expectedServerGen, syncOptionsError) = ParseSyncConflictAndPrecondition(context, values);
        if (syncOptionsError is not null)
        {
            return syncOptionsError;
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();

        SynchronizeReplicaConflict[]? conflicts = null;
        int? appliedAdds = null;
        int? appliedUpdates = null;
        int? appliedDeletes = null;
        ServiceLayerEditResult[]? addEditResults = null;

        // Upload/bidirectional sync with edits is applied through the canonical replica-sync
        // pipeline: it detects server-side conflicts against the replica's base generation, applies
        // non-conflicting edits via the shared edit pipeline, and writes durable conflict records
        // when supported. Download-only syncs and empty uploads skip the pipeline entirely.
        long uploadServerGen = 0;
        var didUpload = false;
        var uploadReplayed = false;
        if (!string.IsNullOrWhiteSpace(editsJson))
        {
            if (!TryParseSynchronizeReplicaEdits(editsJson!, replicaLayers, out var layerEdits, out var parseError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid edits parameter", [parseError!]);
            }

            if (DescribeEditsOutsideUpload(layerEdits, directions) is { } directionError)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid edits parameter", [directionError]);
            }

            // Retry safety: a field client that times out re-sends the identical upload, and the
            // retry passes the cursor compare-and-set below because it reads the cursor the first attempt
            // committed, so its adds were inserted a second time. Each applied upload is recorded under
            // the client's key (Idempotency-Key header or GSR editsUploadID) or, without one, under a
            // fingerprint of its inputs, and a retry replays the recorded outcome instead of re-applying.
            // A fingerprint key includes the replica's upload cursor, so a retry finds the record written
            // for the cursor the first attempt committed, while the same edits deliberately sent again after
            // another upload get a fresh key. An in-flight duplicate is held off by a reservation and gets
            // 409 rather than racing the first attempt. Every upload that committed rows is recorded, a
            // partially failed one included, so a retry never applies committed rows a second time.
            DistributedReplicaUploadIdempotencyStore? uploadStore = null;
            ReplicaUploadIdempotencyScope? uploadScope = null;
            string? uploadFingerprint = null;
            string? uploadReservation = null;
            var keylessUpload = false;
            ReplicaUploadRecord? replayedUpload = null;
            if (!layerEdits.IsDefaultOrEmpty)
            {
                if (!TryResolveReplicaUploadKey(context, values, out var explicitUploadKey, out var uploadKeyError))
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid synchronizeReplica request",
                        [uploadKeyError!]);
                }

                if (IdempotencyCaller.Resolve(context) is not { } uploadCaller)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid synchronizeReplica request",
                        [IdempotencyCaller.UnbindableCallerMessage]);
                }

                uploadStore = context.RequestServices.GetRequiredService<DistributedReplicaUploadIdempotencyStore>();
                uploadFingerprint = ComputeReplicaUploadFingerprint(new ReplicaUploadFingerprintInput
                {
                    SyncDirection = syncDirection,
                    RollbackOnFailure = rollbackOnFailure,
                    LastWriteWins = lastWriteWins,
                    EditsJson = editsJson!,
                    ExpectedServerGen = expectedServerGen,
                });
                keylessUpload = explicitUploadKey is null;
                // The replica's stored service id, not the route value: service lookup is case-insensitive,
                // so path casing must not fork the key.
                var scope = new ReplicaUploadIdempotencyScope(
                    replica.ServiceId,
                    replicaId,
                    uploadCaller,
                    keylessUpload
                        ? FingerprintUploadKey(uploadFingerprint, replica.UploadBaseGeneration)
                        : "key:" + explicitUploadKey);
                uploadScope = scope;

                var recordedUpload = await uploadStore.TryGetAsync(scope, cancellationToken);
                if (recordedUpload is not null)
                {
                    if (!string.Equals(recordedUpload.Fingerprint, uploadFingerprint, StringComparison.Ordinal))
                    {
                        return StandardErrorHelpers.CreateBadRequest(context,
                            "Invalid synchronizeReplica request",
                            ["The upload key was already used for a different upload. Send new edits with a new key."]);
                    }

                    replayedUpload = recordedUpload;
                }
                else
                {
                    uploadReservation = await uploadStore.TryReserveAsync(scope, cancellationToken);
                    if (uploadReservation is null)
                    {
                        return StandardErrorHelpers.CreateConflict(context,
                            $"An identical synchronizeReplica upload for replica '{replicaId}' is still being applied. Retry after it completes.");
                    }
                }
            }

            if (replayedUpload is not null)
            {
                activity?.SetTag("honua.sync.upload_replayed", true);
                appliedAdds = replayedUpload.AppliedAdds;
                appliedUpdates = replayedUpload.AppliedUpdates;
                appliedDeletes = replayedUpload.AppliedDeletes;
                conflicts = replayedUpload.Conflicts;
                addEditResults = replayedUpload.EditResults is { Length: > 0 } replayedEditResults
                    ? replayedEditResults
                    : returnIdsForAdds ? replayedUpload.AddResults ?? [] : null;

                // The download half of a replay is assembled fresh from the live change log, so it must be
                // acknowledged at the live generation; the recorded upload generation would make the client
                // receive everything committed since then a second time. Never move a cursor backwards.
                uploadServerGen = Math.Max(
                    await changeTracker.GetCurrentGenerationAsync(cancellationToken),
                    Math.Max(replayedUpload.ServerGeneration, replica.LastSyncGeneration));
                didUpload = true;
                uploadReplayed = true;
            }

            if (!layerEdits.IsDefaultOrEmpty && replayedUpload is null)
            {
                var uploadBounds = new SyncDownloadBounds(
                    acknowledgedServerGen, replica.LastSyncGeneration, await changeTracker.GetCurrentGenerationAsync(cancellationToken));
                layerEdits = WithHeldGenerations(layerEdits, syncLayerGens, uploadBounds);
                var uploadBase = new ReplicaUploadBase(replicaId, SmallestHeldGeneration(layerEdits.Select(static layer => layer.HeldGeneration ?? 0)));
                if (await CheckReplicaUploadCompactionAsync(context, uploadBase, cancellationToken) is { } compactionConflict)
                {
                    await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                    return compactionConflict;
                }

                ReplicaLayerReceiptTracker? receiptTracker = null;
                try
                {
                    var editLimits = context.RequestServices
                        .GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Configuration.LimitsOptions>>()
                        .Value.Edits;
                    var limitError = ValidateUploadEditLimits(layerEdits, editLimits);
                    if (limitError is not null)
                    {
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                        return StandardErrorHelpers.CreateBadRequest(context, limitError);
                    }

                    var editsHandler = context.RequestServices.GetRequiredService<FeatureServerEditsHandler>();
                    var syncService = context.RequestServices.GetRequiredService<ReplicaSyncService>();
                    var applier = new FeatureServerReplicaEditApplier(editsHandler, editLimits);
                    var serverStateCapturer = CreateReplicaServerStateCapturer(context, replicaLayers);
                    var uploadRequest = new ReplicaSyncRequest(
                        ReplicaId: replicaId,
                        ServiceId: serviceId,
                        Direction: string.Equals(syncDirection, "upload", StringComparison.OrdinalIgnoreCase)
                            ? ReplicaSyncDirection.Upload
                            : ReplicaSyncDirection.Bidirectional,
                        BaseGeneration: replica.LastSyncGeneration,
                        LayerEdits: layerEdits,
                        LastWriteWins: lastWriteWins,
                        SyncOperationId: context.TraceIdentifier,
                        RollbackOnFailure: rollbackOnFailure)
                    {
                        ExpectedMaxGeneration = expectedServerGen
                    };
                    var layerReceipts = await ReplicaUploadLayerReceipts.LoadAsync(
                        uploadStore!,
                        new ReplicaUploadLayerReceiptScope(uploadScope!.Value, replica.UploadBaseGeneration, uploadRequest),
                        cancellationToken);
                    receiptTracker = new ReplicaLayerReceiptTracker(applier, layerReceipts);
                    applier.ReceiptTracker = receiptTracker;
                    var syncRequest = uploadRequest with { LayerEdits = layerReceipts.Unrecorded(layerEdits) };

                    var serviceReport = await syncService.ApplyUploadAsync(
                        syncRequest,
                        applier,
                        serverStateCapturer,
                        FeatureServerReplicaClientStateSerializer.Instance,
                        cancellationToken);
                    var report = CombineWithRecordedLayers(serviceReport, layerReceipts.Recorded);
                    var serverConflictStates = report.ServerStates
                        ?? new Dictionary<(int PublicLayerId, long ObjectId), string>();

                    conflicts = MapSyncConflicts(report.Conflicts);

                    // Attach the client (uploaded) and pre-apply server state snapshots to the durable
                    // conflict records the sync service wrote, so the operator conflict-review API can
                    // render the field/geometry comparison.
                    //
                    // This runs BEFORE the batch-failure return. With rollbackOnFailure=false an
                    // unrelated row can fail while a conflicting edit commits, and under manualReview the
                    // conflicting edit is withheld deliberately — in both cases report.Success can be false
                    // while durable conflicts exist. Returning first left those records with no envelopes,
                    // so every later acceptClient/keepServer resolved to NotApplicable and the recorded
                    // client intent became unresolvable.
                    if (!report.Conflicts.IsDefaultOrEmpty)
                    {
                        var conflictRepository = context.RequestServices.GetRequiredService<IReplicaConflictRepository>();
                        // Uncancellable: the conflicts are already durable at this point, and under
                        // manualReview the record is the ONLY copy of the withheld client edit. A client
                        // disconnect here left the record with no client-state envelope, so after the
                        // settle window acceptClient had nothing to apply and the edit was permanently
                        // unresolvable.
                        var refinedTypes = await AttachConflictStatesAsync(
                            conflictRepository, report.Conflicts, layerEdits, serverConflictStates, CancellationToken.None);

                        // Mirror the refined classification onto the transient synchronize response so the
                        // wire hint matches the durable conflict record the review API returns.
                        if (conflicts is not null && refinedTypes.Count > 0)
                        {
                            // Keyed by request slot: several occurrences of the same object can refine
                            // differently (one geometry-only, another attribute-changing), and collapsing
                            // them by object id gave every wire conflict one type while the durable records
                            // were refined individually.
                            foreach (var wireConflict in conflicts.Where(
                                c => refinedTypes.ContainsKey((c.LayerId, c.EditIndex))))
                            {
                                wireConflict.ConflictType = (int)refinedTypes[(wireConflict.LayerId, wireConflict.EditIndex)];
                            }
                        }
                    }

                    var partialResults = !report.Success && !rollbackOnFailure
                        ? CollectPerRowFailureResults(report, CombineEditResults(applier, layerReceipts.Recorded))
                        : null;
                    if (!report.Success && partialResults is null)
                    {
                        // Every layer that committed rows holds its own receipt, so the upload key is freed: a retry
                        // replays each layer whose edits are unchanged and re-attempts the others.
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Uploaded replica edits failed to apply.",
                            DescribeUploadFailure(report));
                    }

                    // Record the applied upload before the cursor compare-and-set below: the edits are
                    // committed whether or not this request's cursor update wins, so a retry must replay them
                    // rather than apply them again. Uncancellable for the same reason.
                    var uploadRecord = new ReplicaUploadRecord
                    {
                        Fingerprint = uploadFingerprint!,
                        AppliedAdds = report.AppliedAdds,
                        AppliedUpdates = report.AppliedUpdates,
                        AppliedDeletes = report.AppliedDeletes,
                        AddResults = CombineAddResults(applier, layerReceipts.Recorded),
                        EditResults = partialResults,
                        Conflicts = conflicts,
                        ServerGeneration = report.ServerGeneration
                    };
                    if (!await RecordReplicaUploadAsync(uploadStore, uploadScope, uploadReservation, uploadRecord))
                    {
                        // The replica keeps its upload cursor, so a retry finds what each layer committed.
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                        return StandardErrorHelpers.CreateServiceUnavailable(
                            context, "The upload was applied but could not be recorded. Send the same upload again to get its result.");
                    }

                    // A keyless retry that arrives after the cursor update commits reads the advanced upload
                    // cursor, so the record is also written under the fingerprint key for that cursor.
                    if (keylessUpload && uploadScope is { } committedScope && report.ServerGeneration != replica.UploadBaseGeneration)
                    {
                        await RecordReplicaUploadAsync(
                            uploadStore,
                            committedScope with { UploadKey = FingerprintUploadKey(uploadFingerprint!, report.ServerGeneration) },
                            uploadReservation,
                            uploadRecord);
                    }

                    appliedAdds = report.AppliedAdds;
                    appliedUpdates = report.AppliedUpdates;
                    appliedDeletes = report.AppliedDeletes;
                    addEditResults = partialResults ?? (returnIdsForAdds ? uploadRecord.AddResults : null);
                    uploadServerGen = report.ServerGeneration;
                    didUpload = true;
                }
                catch
                {
                    if (receiptTracker is not { HasUnrecordedDispatch: true })
                    {
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                    }

                    throw;
                }
            }
        }

        // Capture the upload checkpoint separately from the acknowledged download cursor.
        // Upload-only calls have delivered no server changes, so they cannot advance that cursor.
        long currentGen = didUpload
            ? uploadServerGen
            : await changeTracker.GetCurrentGenerationAsync(cancellationToken);

        // Download / bidirectional sync: assemble the server-to-client delta and deliver it in the
        // response. Without it the download direction would return success with no edits and never advance
        // the serverGen, so server-side changes committed after createReplica would never be delivered.
        // The delta is assembled with the same change-tracking engine extractChanges uses. The "since"
        // cursor is the generation the client says it already holds (replicaServerGen, the serverGen from
        // its preceding extractChanges/createReplica) when supplied, otherwise the replica's recorded
        // last-sync generation. Durable upload provenance excludes changes already known to this replica
        // without skipping other clients' intervening changes.
        LayerChanges[]? downloadEdits = null;
        ReplicaInfoLayerServerGeneration[]? downloadLayerServerGens = null;
        var downloadWatermark = replica.LastSyncGeneration;
        var downloadExceededTransferLimit = false;
        var downloadFullResync = false;
        var nextResync = ResyncOf(replica);
        if (isDownloadDirection)
        {
            var outcome = await ExecuteReplicaDownloadAsync(
                new SyncDownloadContext(context, changeTracker),
                new SyncDownloadRequest
                {
                    Replica = replica,
                    ReplicaLayers = replicaLayers,
                    DownloadLayerIds = directions.DownloadLayerIds,
                    SyncLayerGens = syncLayerGens,
                    Bounds = new SyncDownloadBounds(acknowledgedServerGen, replica.LastSyncGeneration, currentGen)
                },
                cancellationToken);
            if (outcome.Error is not null)
            {
                return outcome.Error;
            }

            downloadEdits = outcome.Edits;
            downloadWatermark = outcome.WatermarkAfter(replica.LastSyncGeneration);
            downloadExceededTransferLimit = outcome.ExceededTransferLimit;
            downloadFullResync = outcome.StartsFullResync;
            nextResync = outcome.NextResync;
            downloadLayerServerGens = outcome.LayerServerGens;
        }

        var updated = replica with
        {
            LastSyncTime = DateTimeOffset.UtcNow,
            LastSyncGeneration = downloadWatermark,
            // A replayed upload applied nothing, so it keeps the upload cursor its fingerprint record is keyed to.
            UploadBaseGeneration = didUpload && !uploadReplayed ? currentGen : replica.UploadBaseGeneration,
            ResyncTargetGeneration = nextResync.Target,
            ResyncOriginGeneration = nextResync.Origin
        };

        // Compare-and-set against the cursors read at the top of the handler: a concurrent
        // synchronizeReplica of the same replica (retrying mobile clients) that committed first
        // wins, and this request is rejected instead of regressing the winner's cursor — which
        // would make the replica re-download its own uploaded edits or skip server changes.
        var syncStateUpdated = await replicaStore.TrySetSyncStateAsync(
            updated,
            replica.LastSyncGeneration,
            replica.UploadBaseGeneration,
            cancellationToken: cancellationToken);
        if (!syncStateUpdated)
        {
            return StandardErrorHelpers.CreateConflict(
                context,
                $"Replica '{replicaId}' was synchronized by a concurrent request. Re-run extractChanges and retry the synchronization from the new server generation.");
        }

        // The stored cursor can be past what this client holds when it repeats a request whose response was lost.
        downloadLayerServerGens ??= ToLayerServerGenerations(ResolveHeldGenerations(
            publicLayerIds,
            syncLayerGens,
            new SyncDownloadBounds(acknowledgedServerGen, updated.LastSyncGeneration, currentGen)));
        var reachedGeneration = downloadLayerServerGens.Min(static layer => layer.ServerGen);
        var isPerLayer = string.Equals(replica.SyncModel, "perLayer", StringComparison.OrdinalIgnoreCase);
        var reportedGenerations = downloadFullResync || acknowledgedServerGen is not null
            ? downloadLayerServerGens
            : ReportedLayerGenerations(downloadLayerServerGens, directions, syncLayerGens);
        var response = new SynchronizeReplicaResponse
        {
            Success = true,
            ReplicaId = replicaId,
            SyncDirection = syncDirection,
            ServerGen = isPerLayer ? null : reachedGeneration,
            Edits = downloadEdits,
            LayerServerGens = isPerLayer ? reportedGenerations : null,
            AppliedAdds = appliedAdds,
            AppliedUpdates = appliedUpdates,
            AppliedDeletes = appliedDeletes,
            EditResults = addEditResults,
            Conflicts = conflicts,
            ExceededTransferLimit = downloadExceededTransferLimit ? true : null,
            FullResyncRequired = downloadFullResync ? true : null
        };

        return Results.Json(response, FeatureServerJsonContext.Default.SynchronizeReplicaResponse, contentType: "application/json");
    }

    // The Idempotency-Key header and editsUploadId must agree when both are present.
    private static bool TryResolveReplicaUploadKey(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values,
        out string? key,
        out string? error)
    {
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var headerKey, out error))
        {
            key = null;
            return false;
        }

        string? uploadIdKey = null;
        var uploadId = GetValueString(values, "editsUploadID");
        if (uploadId is not null && !ApplyEditsIdempotency.TryValidateKey(uploadId, "editsUploadID", out uploadIdKey, out error))
        {
            key = null;
            return false;
        }

        if (headerKey is not null && uploadIdKey is not null && !string.Equals(headerKey, uploadIdKey, StringComparison.Ordinal))
        {
            key = null;
            error = $"The {ApplyEditsIdempotency.HeaderName} header and editsUploadID must match when both are supplied.";
            return false;
        }

        key = headerKey ?? uploadIdKey;
        return true;
    }

    private static FeatureServerReplicaServerStateCapturer CreateReplicaServerStateCapturer(
        HttpContext context,
        IReadOnlyList<ReplicaLayerV2> replicaLayers)
    {
        var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var layersByPublicLayerId = replicaLayers
            .DistinctBy(static layer => layer.PublicLayerId)
            .ToDictionary(static layer => layer.PublicLayerId, static layer => (layer.Resource, (MetadataV2Layer?)layer.Publication));
        return new FeatureServerReplicaServerStateCapturer(featureReader, filterExpressionService, layersByPublicLayerId);
    }

    // Never regress a replica's stored sync watermark backwards when an older replicaServerGen retry is windowed.
    internal static long ClampDownloadWatermark(long currentLastSyncGeneration, long downloadThroughGeneration)
        => Math.Max(currentLastSyncGeneration, downloadThroughGeneration);

    internal sealed class ReplicaUploadFingerprintInput
    {
        public required string SyncDirection { get; init; }
        public required bool RollbackOnFailure { get; init; }
        public required bool LastWriteWins { get; init; }
        public required string EditsJson { get; init; }
        public long? ExpectedServerGen { get; init; }
    }

    // Hash the effective rollback semantics so omitted rollbackOnFailure (which defaults to true) matches explicit true and never collides with explicit false.
    internal static string ComputeReplicaUploadFingerprint(ReplicaUploadFingerprintInput input)
    {
        var material = string.Concat(
            input.SyncDirection.Trim().ToLowerInvariant(), "\n",
            input.RollbackOnFailure ? "rollback" : "best-effort", "\n",
            input.LastWriteWins ? "lastWriteWins" : "manualReview", "\n",
            input.ExpectedServerGen is { } gen ? $"expectedServerGen:{gen.ToString(CultureInfo.InvariantCulture)}\n" : string.Empty,
            input.EditsJson);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    private static string FingerprintUploadKey(string fingerprint, long uploadCursor)
        => string.Concat("fingerprint:", fingerprint, ":", uploadCursor.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // The receipt write is refused when another request owns the key, so an expired reservation cannot overwrite a newer one.
    private static Task<bool> RecordReplicaUploadAsync(
        DistributedReplicaUploadIdempotencyStore? store,
        ReplicaUploadIdempotencyScope? scope,
        string? reservationToken,
        ReplicaUploadRecord record)
        => store is not null && scope is { } heldScope && reservationToken is not null
            ? store.RecordAsync(heldScope, reservationToken, record)
            : Task.FromResult(true);

    // Release compares and deletes only this request's token, so it cannot discard a recorded upload or another request's reservation.
    private static Task ReleaseReplicaUploadReservationAsync(
        DistributedReplicaUploadIdempotencyStore? store,
        ReplicaUploadIdempotencyScope? scope,
        string? reservationToken)
        => store is not null && scope is { } heldScope && reservationToken is not null
            ? store.ReleaseAsync(heldScope, reservationToken)
            : Task.CompletedTask;

    private static (bool LastWriteWins, long? ExpectedServerGen, IResult? Error) ParseSyncConflictAndPrecondition(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        if (!TryParseConflictHandling(values, out var lastWriteWins, out var conflictHandlingError))
        {
            return (default, null, StandardErrorHelpers.CreateBadRequest(
                context, "Invalid conflictHandling parameter", [conflictHandlingError!]));
        }

        var (expectedServerGen, expectedServerGenError) = ParseExpectedServerGen(values);
        if (expectedServerGenError is not null)
        {
            return (default, null, StandardErrorHelpers.CreateBadRequest(
                context, "Invalid expectedServerGen parameter", [expectedServerGenError]));
        }

        return (lastWriteWins, expectedServerGen, null);
    }

    private static (long? ExpectedServerGen, string? Error) ParseExpectedServerGen(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GetValueString(values, "expectedServerGen");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return (null, "expectedServerGen must be a non-negative integer.");
        }

        return (parsed, null);
    }

    // An unrecognized conflictHandling value is a bad request, not a silent last-write-wins, so a misspelled manual review is not committed.
    private static bool TryParseConflictHandling(
        IReadOnlyDictionary<string, StringValues> values,
        out bool lastWriteWins,
        out string? error)
    {
        lastWriteWins = true;
        error = null;

        var raw = GetValueString(values, "conflictHandling");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "lastwritewins":
                lastWriteWins = true;
                return true;
            case "manualreview":
                lastWriteWins = false;
                return true;
            default:
                error = "conflictHandling must be either 'lastWriteWins' or 'manualReview'.";
                return false;
        }
    }

    private static SynchronizeReplicaConflict[]? MapSyncConflicts(
        ImmutableArray<ReplicaSyncConflict> conflicts)
    {
        if (conflicts.IsDefaultOrEmpty)
        {
            return null;
        }

        var result = new SynchronizeReplicaConflict[conflicts.Length];
        for (var i = 0; i < conflicts.Length; i++)
        {
            var conflict = conflicts[i];
            result[i] = new SynchronizeReplicaConflict
            {
                LayerId = conflict.PublicLayerId,
                ObjectId = conflict.ObjectId,
                ConflictType = (int)conflict.ConflictType,
                Applied = conflict.Applied,
                ConflictId = conflict.ConflictId,
                EditIndex = conflict.EditIndex
            };
        }

        return result;
    }

    // Conflict snapshots keep Z and M because a keep-server or merge writes that snapshot back, and dropping the ordinates would flatten a 3D or measured feature.
    internal static string CaptureStateEnvelope(Honua.Core.Features.FeatureStore.Domain.Feature feature)
    {
        var geometry = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
            feature.Geometry, srid: null, geometryLimits: null, includeZ: true, includeM: true);
        // A stored feature is a complete snapshot. Preserve an explicit null geometry so a later
        // keep-server resolution can clear a geometry that the client added after this snapshot.
        return SerializeStateEnvelope(feature.Attributes, geometry, includeGeometry: true);
    }

    // A geometry-only divergence is refined to a geometry conflict once both snapshots exist, and a conflict that cannot be loaded or has neither side captured is left unchanged.
    private static async Task<Dictionary<(int PublicLayerId, int EditIndex), ReplicaConflictType>> AttachConflictStatesAsync(
        IReplicaConflictRepository conflictRepository,
        ImmutableArray<ReplicaSyncConflict> conflicts,
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        IReadOnlyDictionary<(int PublicLayerId, long ObjectId), string> serverStates,
        CancellationToken cancellationToken)
    {
        var refinedTypes = new Dictionary<(int PublicLayerId, int EditIndex), ReplicaConflictType>();
        var clientStates = BuildClientConflictStates(layerEdits);
        foreach (var conflict in conflicts)
        {
            if (conflict.ConflictId is not { Length: > 0 } conflictId)
            {
                continue;
            }

            var key = (conflict.PublicLayerId, conflict.ObjectId);
            // Keyed by request slot, not by object id: a payload may carry several updates for the same
            // object, and keying by id left every one of that object's records holding the LAST
            // envelope — so accepting an earlier conflict wrote the later edit instead of the client
            // intent the operator reviewed.
            clientStates.TryGetValue((conflict.PublicLayerId, conflict.EditIndex), out var clientState);
            serverStates.TryGetValue(key, out var serverState);
            if (clientState is null && serverState is null)
            {
                continue;
            }

            var record = await conflictRepository.GetAsync(conflictId, cancellationToken).ConfigureAwait(false);
            if (record is not { } existing)
            {
                continue;
            }

            // Refine the sync service's operation-only classification now that the geometry/attribute
            // values are available: attributes-agree + geometry-differs is a geometry conflict.
            var refinedType = ReplicaConflictClassifier.Refine(existing.ConflictType, clientState, serverState);
            if (refinedType != existing.ConflictType)
            {
                refinedTypes[(conflict.PublicLayerId, conflict.EditIndex)] = refinedType;
            }

            // Guarded, column-scoped update rather than a whole-record upsert: an operator can resolve
            // this conflict the moment it is listed, while this post-processing is still running, and
            // writing the record back from the read above would reopen that resolution.
            await conflictRepository.TryUpdateDetectionStateAsync(
                new ReplicaConflictDetectionUpdate(
                    conflictId,
                    refinedType,
                    clientState,
                    serverState,
                    ClientEditApplied: null),
                cancellationToken).ConfigureAwait(false);
        }

        return refinedTypes;
    }

    private static Dictionary<(int PublicLayerId, int EditIndex), string> BuildClientConflictStates(
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits)
    {
        var states = new Dictionary<(int, int), string>();
        foreach (var layer in layerEdits)
        {
            var edits = layer.Edits.IsDefault ? ImmutableArray<ReplicaUploadEdit>.Empty : layer.Edits;
            // Keyed by request slot so several operations on the same object each keep their own
            // envelope.
            foreach (var edit in edits
                         .Select((edit, slot) => (
                             Slot: slot,
                             ObjectId: edit.ObjectId,
                             Feature: edit.Payload as GeoServicesFeature))
                         .Where(edit => edit.ObjectId.HasValue && edit.Feature is not null))
            {
                states[(layer.PublicLayerId, edit.Slot)] =
                    SerializeStateEnvelope(
                        edit.Feature!.Attributes,
                        edit.Feature.Geometry,
                        edit.Feature.IncludeGeometry);
            }
        }

        return states;
    }

    // Omitting geometry means an attribute-only update, while a present null clears the geometry.
    internal static string SerializeStateEnvelope(
        IReadOnlyDictionary<string, object?> attributes,
        GeoServicesGeometry? geometry,
        bool includeGeometry)
    {
        var attributeMap = attributes as Dictionary<string, object?> ?? new Dictionary<string, object?>(attributes);
        var attributesJson = System.Text.Json.JsonSerializer.Serialize(
            attributeMap, FeatureServerJsonContext.Default.DictionaryStringObject);
        if (!includeGeometry)
        {
            return $"{{\"attributes\":{attributesJson}}}";
        }

        if (geometry is null)
        {
            return $"{{\"attributes\":{attributesJson},\"geometry\":null}}";
        }

        var geometryJson = System.Text.Json.JsonSerializer.Serialize(
            geometry, FeatureServerJsonContext.Default.GeoServicesGeometry);
        return $"{{\"attributes\":{attributesJson},\"geometry\":{geometryJson}}}";
    }

    private static bool TryParseSynchronizeReplicaEdits(
        string editsJson,
        ReplicaLayerV2[] replicaLayers,
        out ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        out string? error)
    {
        layerEdits = ImmutableArray<ReplicaUploadLayerEdits>.Empty;
        error = null;

        var storageByPublicId = replicaLayers
            .DistinctBy(layer => layer.PublicLayerId)
            .ToDictionary(layer => layer.PublicLayerId, layer => layer.StorageLayerId);

        // BH5-014: build a per-layer resource lookup so TryReadObjectId can resolve the
        // primary OID field name from the layer's schema rather than relying on hardcoded names.
        var resourceByPublicId = replicaLayers
            .DistinctBy(layer => layer.PublicLayerId)
            .ToDictionary(layer => layer.PublicLayerId, layer => layer.Resource);

        if (!TryClassifySynchronizeReplicaEdits(editsJson, out var editsShape, out error))
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<ReplicaUploadLayerEdits>();

        // BH5-013: route any successfully-parsed per-layer payload through the per-layer path,
        // including no-op payloads where every layer has empty Adds/Updates/Deletes arrays (e.g.
        // a client acknowledging receipt on a read-only replica). The Any() guard that was here
        // caused all-empty per-layer payloads to fall through to the legacy flat-form branch,
        // where the per-layer JSON objects were re-deserialized as GeoServicesFeature[] and
        // submitted as phantom creates against the first replica layer.
        if (editsShape == SynchronizeReplicaEditsShape.PerLayer)
        {
            SynchronizeReplicaLayerEdits[]? perLayer;
            try
            {
                perLayer = System.Text.Json.JsonSerializer.Deserialize(
                    editsJson, FeatureServerJsonContext.Default.SynchronizeReplicaLayerEditsArray);
            }
            catch (System.Text.Json.JsonException)
            {
                error = "edits must be a valid JSON array of per-layer edit objects.";
                return false;
            }

            if (perLayer is null)
            {
                error = "edits must be a valid JSON array of per-layer edit objects.";
                return false;
            }

            // Each accepted entry becomes one ReplicaUploadLayerEdits whose edit slots restart at zero,
            // and conflicts are keyed by (layerId, slot) for client-state attachment. A repeated layer
            // id would therefore collide two entries' slots and attach both conflicts to the later
            // payload, so a resolution could write the wrong client state. The GSR per-layer edits
            // shape has no meaning for a repeated layer either, so reject it.
            var seenLayerIds = new HashSet<int>();

            foreach (var entry in perLayer)
            {
                if (entry.Features is not null &&
                    (entry.Adds is not null || entry.Updates is not null || entry.Deletes is not null || entry.DeleteIds is not null)
                    || entry.Deletes is not null && entry.DeleteIds is not null)
                {
                    error = "Use one feature edit envelope per layer; do not mix nested and top-level operations or delete aliases.";
                    return false;
                }
                if (entry.Attachments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                    (entry.Attachments.ValueKind != JsonValueKind.Object || entry.Attachments.EnumerateObject().Any(property =>
                        property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() != 0)))
                {
                    error = "Attachment uploads are not supported by synchronizeReplica; submit feature edits separately.";
                    return false;
                }
                if (entry.Features is { } nested)
                {
                    entry.Adds = nested.Adds;
                    entry.Updates = nested.Updates;
                    entry.Deletes = nested.DeleteIds;
                }
                else
                {
                    entry.Deletes ??= entry.DeleteIds;
                }
                if (!storageByPublicId.TryGetValue(entry.Id, out var storageLayerId))
                {
                    error = $"edits reference layer {entry.Id} which is not part of this replica.";
                    return false;
                }

                if (!seenLayerIds.Add(entry.Id))
                {
                    error = $"edits list layer {entry.Id} more than once; combine its edits into a single entry.";
                    return false;
                }

                var edits = ImmutableArray.CreateBuilder<ReplicaUploadEdit>();
                if (entry.Adds is not null)
                {
                    foreach (var add in entry.Adds)
                    {
                        edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: add));
                    }
                }

                if (entry.Updates is not null)
                {
                    // BH5-014: resolve the OID field name from the layer's schema so updates on
                    // layers with a custom ObjectId field name are correctly keyed for conflict detection.
                    var layerResource = resourceByPublicId[entry.Id];
                    foreach (var update in entry.Updates)
                    {
                        edits.Add(new ReplicaUploadEdit(
                            FeatureEditOperationKind.Update,
                            ObjectId: TryReadObjectId(update, layerResource),
                            Payload: update));
                    }
                }

                if (entry.Deletes is not null)
                {
                    foreach (var deleteId in entry.Deletes)
                    {
                        edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Delete, ObjectId: deleteId, Payload: null));
                    }
                }

                if (edits.Count > 0)
                {
                    builder.Add(new ReplicaUploadLayerEdits(entry.Id, storageLayerId, edits.ToImmutable()));
                }
            }

            layerEdits = builder.ToImmutable();
            return true;
        }

        if (editsShape == SynchronizeReplicaEditsShape.EmptyArray)
        {
            return true;
        }

        // Legacy flat form: an array of features applied as adds to the first replica layer.
        GeoServicesFeature[]? features;
        try
        {
            features = System.Text.Json.JsonSerializer.Deserialize(
                editsJson, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "edits must be a valid JSON array of features or per-layer edit objects.";
            return false;
        }

        if (features is { Length: > 0 })
        {
            var firstLayer = replicaLayers[0];
            var edits = ImmutableArray.CreateBuilder<ReplicaUploadEdit>(features.Length);
            foreach (var feature in features)
            {
                edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: feature));
            }

            builder.Add(new ReplicaUploadLayerEdits(firstLayer.PublicLayerId, firstLayer.StorageLayerId, edits.ToImmutable()));
        }

        layerEdits = builder.ToImmutable();
        return true;
    }

    private enum SynchronizeReplicaEditsShape
    {
        EmptyArray,
        PerLayer,
        FlatFeatures
    }

    private static bool TryClassifySynchronizeReplicaEdits(
        string editsJson,
        out SynchronizeReplicaEditsShape shape,
        out string? error)
    {
        shape = SynchronizeReplicaEditsShape.EmptyArray;
        error = null;

        System.Text.Json.JsonDocument document;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(editsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "edits must be a valid JSON array of features or per-layer edit objects.";
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                error = "edits must be a JSON array of features or per-layer edit objects.";
                return false;
            }

            var hasEntries = false;
            var allPerLayer = true;
            var allFlatFeatures = true;
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                hasEntries = true;
                if (entry.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    error = "edits array entries must be JSON objects.";
                    return false;
                }

                allPerLayer &= IsSynchronizeReplicaLayerEditObject(entry);
                allFlatFeatures &= IsGeoServicesFeatureObject(entry);
            }

            if (!hasEntries)
            {
                shape = SynchronizeReplicaEditsShape.EmptyArray;
                return true;
            }

            if (allPerLayer)
            {
                shape = SynchronizeReplicaEditsShape.PerLayer;
                return true;
            }

            if (allFlatFeatures)
            {
                shape = SynchronizeReplicaEditsShape.FlatFeatures;
                return true;
            }
        }

        error = "edits must be a JSON array containing either feature objects or per-layer edit objects.";
        return false;
    }

    private static bool IsSynchronizeReplicaLayerEditObject(System.Text.Json.JsonElement entry)
        => HasProperty(entry, "id")
           && (HasProperty(entry, "adds")
               || HasProperty(entry, "features")
               || HasProperty(entry, "deleteIds")
               || HasProperty(entry, "updates")
               || HasProperty(entry, "deletes"));

    private static bool IsGeoServicesFeatureObject(System.Text.Json.JsonElement entry)
        => HasProperty(entry, "attributes")
           || HasProperty(entry, "geometry");

    private static bool HasProperty(System.Text.Json.JsonElement entry, string propertyName)
    {
        return entry.EnumerateObject().Any(
            property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase));
    }

    internal static long? TryReadObjectId(GeoServicesFeature feature, MetadataV2Object resource)
    {
        if (feature.Attributes is null)
        {
            return null;
        }

        // BH5-014: resolve the canonical OID field name from the layer's schema first.
        // FindPrimaryIdField returns the field with the 'id.primary' semantic role, falling back
        // to fields named 'objectid' or 'id'. Only if the schema yields no match do we fall
        // through to the legacy hardcoded name list for backward compatibility with ad-hoc payloads.
        var schemaOidName = resource.FindPrimaryIdField()?.Name;
        if (schemaOidName is not null &&
            FeatureServerValueParser.TryConvertToLong(
                FindAttributeValueIgnoreCase(feature.Attributes, schemaOidName), out var schemaObjectId))
        {
            return schemaObjectId;
        }

        foreach (var (key, value) in feature.Attributes)
        {
            if ((key.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("objectid", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("fid", StringComparison.OrdinalIgnoreCase)) &&
                FeatureServerValueParser.TryConvertToLong(value, out var objectId))
            {
                return objectId;
            }
        }

        return null;
    }

    private static object? FindAttributeValueIgnoreCase(
        Dictionary<string, object?> attributes,
        string name)
    {
        if (attributes.TryGetValue(name, out var exact))
        {
            return exact;
        }

        foreach (var (key, candidate) in attributes)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<IResult> HandleUnRegisterReplica(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.unRegisterReplica");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var unsupportedBackend = RequireReplicaPersistenceSupport(context);
        if (unsupportedBackend is not null)
        {
            return unsupportedBackend;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var writeAccessError = await RequireAnyServiceResourceWriteAccessBeforeBodyAsync(
            context,
            service,
            snapshot,
            cancellationToken);
        if (writeAccessError != null)
        {
            return writeAccessError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid unRegisterReplica request",
                [readError ?? "Invalid request body."]);
        }

        var replicaId = GetValueString(values, "replicaID");
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "replicaID parameter is required");
        }

        activity?.SetTag("honua.replicaId", replicaId);

        var replica = await replicaStore.GetAsync(replicaId, cancellationToken);
        if (replica == null ||
            !await ReplicasOf(service, context).IncludeAsync(replica.ServiceId, cancellationToken).ConfigureAwait(false))
        {
            return ReplicaNotFound(context, replicaId);
        }

        if (!IsReplicaOwnerOrAdmin(context, replica.OwnerId))
        {
            return ReplicaNotFound(context, replicaId);
        }

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Write, cancellationToken).ConfigureAwait(false);

        if (!TryResolveReplicaLayersV2(context, service, snapshot, replica, replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return replicaLayerError ?? ReplicaNotFound(context, replicaId);
        }

        var unregisterRbacError = await RequireReplicaWriteAccessV2Async(
            context,
            service,
            replicaLayers,
            cancellationToken);
        if (unregisterRbacError != null)
        {
            return unregisterRbacError;
        }

        var removed = await replicaStore.RemoveAsync(replicaId, cancellationToken);
        if (!removed)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Replica '{replicaId}' not found.");
        }

        var response = new SuccessResponse { Success = true };
        return Results.Json(response, FeatureServerJsonContext.Default.SuccessResponse, contentType: "application/json");
    }

    private readonly record struct ReplicationServiceValidationResult(
        MetadataV2Service? Service,
        MetadataV2GraphSnapshot? Snapshot,
        IResult? ErrorResult);

    private static IResult ReplicaNotFound(HttpContext context, string replicaId)
        => StandardErrorHelpers.CreateNotFound(context, $"Replica '{replicaId}' was not found for this service.");

    private sealed record ReplicaLayerV2(
        int PublicLayerId,
        int StorageLayerId,
        MetadataV2Layer Publication,
        MetadataV2Object Resource)
    {
        // Only the server's own features table records the change generations a replica syncs from.
        public bool IsServerManaged { get; init; } = true;
    }

    private static IResult? RefuseSourceBackedReplicaLayer(HttpContext context, IEnumerable<ReplicaLayerV2> layers)
        => layers.FirstOrDefault(static layer => !layer.IsServerManaged) is { } sourceBacked
            ? StandardErrorHelpers.CreateBadRequest(
                context,
                $"Layer {sourceBacked.PublicLayerId} is published from a table in a connected database and cannot be replicated, "
                + "because changes to that table are not tracked for sync. Remove it from the replica's layers, "
                + "or read it through FeatureServer query or OGC API Features.")
            : null;

    private static ServiceReplicas ReplicasOf(MetadataV2Service service, HttpContext context)
        => new(context.RequestServices.GetRequiredService<IResourceValidator>(), service);

    private static async Task<ReplicationServiceValidationResult> ValidateReplicationServiceV2Async(
        string serviceId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return new ReplicationServiceValidationResult(null, null, serviceValidationResult.ErrorResult);
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return new ReplicationServiceValidationResult(serviceValidationResult.Service!, snapshot, null);
    }

    private static ReplicaLayerV2[] ResolveServiceReplicaLayersV2(
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context)
    {
        return
        [
            ..snapshot.PublicationsForService(service.Metadata.Id)
                .Where(publication => snapshot.IsRoutable(publication, ServiceProtocols.FeatureServer))
                .Where(publication => TenantScopeHelpers.IsPublicationVisible(
                    context, publication, snapshot.ResolveResource(publication), service))
                .Select(publication =>
                {
                    var resource = snapshot.ResolveResource(publication);
                    var storageLayerId = snapshot.ResolveStorageLayerId(publication, resource);
                    // publicLayerId falls back to storageLayerId, so once storageLayerId is
                    // known non-null, publicLayerId is guaranteed non-null too — no separate
                    // null check needed for it (a prior `publicLayerId is not null` check here
                    // was always true and has been removed).
                    if (resource is null || storageLayerId is null)
                    {
                        return null;
                    }

                    var publicLayerId = publication.LayerIndex ?? storageLayerId.Value;
                    return new ReplicaLayerV2(publicLayerId, storageLayerId.Value, publication, resource)
                    {
                        IsServerManaged = TracksChangesForSync(snapshot, (publication, resource))
                    };
                })
                .Where(layer => layer is not null)
                .Select(layer => layer!)
                // A resource can be published through several adapters under the same
                // service-local layer ID (for example OData plus GSR FeatureServer).
                // Replication needs one deterministic feature/table resource per public
                // ID; otherwise dictionary lookups throw before access checks run.
                .Where(layer => layer.Resource.Type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table)
                .OrderBy(layer => layer.Publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer ? 0 : 1)
                .ThenByDescending(layer => layer.Publication.IsPrimary)
                .ThenBy(layer => layer.Publication.Metadata.Id, StringComparer.Ordinal)
                .DistinctBy(layer => layer.PublicLayerId)
                .OrderBy(layer => layer.PublicLayerId)
        ];
    }

    private static readonly AuthorizationOperation[] _replicaReadOperations = [AuthorizationOperation.Query];

    private static readonly AuthorizationOperation[] _replicaWriteOperations =
        [AuthorizationOperation.Update, AuthorizationOperation.Insert, AuthorizationOperation.Delete];

    private static (long? Generation, string? Error) ReadAcknowledgedServerGen(IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GetValueString(values, "replicaServerGen");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        return long.TryParse(
                raw.Trim(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var generation) && generation >= 0
            ? (generation, null)
            : (null, "replicaServerGen must be a non-negative integer.");
    }

    private static IResult? RequireAccessToEach(ResourceAccessSet access, IEnumerable<ReplicaLayerV2> layers)
        => layers.Select(layer => access.RequireAccess(layer.Resource)).FirstOrDefault(static error => error is not null);

    private static Task<ResourceAccessSet> ResolveReplicaLayerAccessAsync(
        HttpContext context,
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        AccessScope scope,
        CancellationToken cancellationToken)
        => AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            ResolveServiceReplicaLayersV2(service, snapshot, context).Select(layer => layer.Resource),
            service,
            scope == AccessScope.Write ? _replicaWriteOperations : _replicaReadOperations,
            cancellationToken);

    private static bool TryResolveReplicaLayerIdsV2(
        HttpContext context,
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        ResourceAccessSet access,
        string? layersParam,
        out int[] layerIds,
        out IResult? error)
    {
        layerIds = [];
        error = null;

        if (string.IsNullOrWhiteSpace(layersParam))
        {
            var serviceLayers = ResolveServiceReplicaLayersV2(service, snapshot, context);
            var accessibleLayers = serviceLayers
                .Where(layer => access.IsAccessible(layer.Resource))
                .ToArray();

            if (accessibleLayers.Length == 0)
            {
                error = access.RequireAny(serviceLayers.Select(layer => layer.Resource))
                        ?? StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
                return false;
            }

            error = RefuseSourceBackedReplicaLayer(context, accessibleLayers);
            layerIds = [.. accessibleLayers.Select(static layer => layer.PublicLayerId)];
            return error is null;
        }

        var layerById = ResolveServiceReplicaLayersV2(service, snapshot, context)
            .ToDictionary(layer => layer.PublicLayerId);

        // Accept both the comma-separated form (layers=0 / layers=0,1) and the GSR
        // JSON-array form (layers=[0] / layers=[0,1]) that the GSR API for Python
        // (FeatureLayerCollection.extract_changes / create_replica) sends.
        var tokens = StripLayerListBrackets(layersParam).Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Any(token => token.Length == 0))
        {
            error = StandardErrorHelpers.CreateBadRequest(
                context,
                "layers parameter must contain only numeric layer IDs.");
            return false;
        }

        var ids = new HashSet<int>();

        foreach (var token in tokens)
        {
            if (!int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id))
            {
                error = StandardErrorHelpers.CreateBadRequest(
                    context,
                    "layers parameter must contain only numeric layer IDs.");
                return false;
            }

            if (!layerById.TryGetValue(id, out var layer))
            {
                error = StandardErrorHelpers.CreateBadRequest(
                    context,
                    "layers parameter contains one or more invalid layer IDs for this service.");
                return false;
            }

            var accessError = access.RequireAccess(layer.Resource) ?? RefuseSourceBackedReplicaLayer(context, [layer]);
            if (accessError != null)
            {
                error = accessError;
                return false;
            }

            ids.Add(id);
        }

        if (ids.Count == 0)
        {
            error = StandardErrorHelpers.CreateBadRequest(
                context,
                "layers parameter must contain at least one layer ID.");
            return false;
        }

        layerIds = ids.ToArray();
        return true;
    }

    private static bool TryResolveReplicaLayersV2(
        HttpContext context,
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        ReplicaState replica,
        ResourceAccessSet access,
        out ReplicaLayerV2[] layers,
        out IResult? error)
    {
        layers = [];
        error = null;

        var serviceLayerById = ResolveServiceReplicaLayersV2(service, snapshot, context)
            .ToDictionary(layer => layer.PublicLayerId);
        var resolved = new List<ReplicaLayerV2>(replica.LayerIds.Length);

        foreach (var layerId in replica.LayerIds.Distinct())
        {
            if (!serviceLayerById.TryGetValue(layerId, out var layer))
            {
                error = StandardErrorHelpers.CreateNotFound(
                    context,
                    $"Replica '{replica.ReplicaId}' not found for service '{service.EffectivePublicName}'.");
                return false;
            }

            var accessError = access.RequireAccess(layer.Resource) ?? RefuseSourceBackedReplicaLayer(context, [layer]);
            if (accessError != null)
            {
                error = accessError;
                return false;
            }

            resolved.Add(layer);
        }

        if (resolved.Count == 0)
        {
            error = StandardErrorHelpers.CreateNotFound(
                context,
                $"Replica '{replica.ReplicaId}' not found for service '{service.EffectivePublicName}'.");
            return false;
        }

        layers = resolved.ToArray();
        return true;
    }

    private static bool TryParseReplicaBooleanQuery(
        HttpContext context,
        string parameterName,
        out bool value,
        out IResult? error)
    {
        value = false;
        error = null;

        if (!context.Request.Query.TryGetValue(parameterName, out var values) || values.Count == 0)
        {
            return true;
        }

        if (bool.TryParse(values[0], out value))
        {
            return true;
        }

        error = StandardErrorHelpers.CreateBadRequest(
            context,
            $"{parameterName} must be a boolean value.");
        return false;
    }

    private static ReplicaState ToReplicaState(ReplicaRecord record) => new(
        record.ReplicaId,
        record.ReplicaName,
        record.ServiceId,
        record.SyncModel,
        record.LayerIds,
        record.CreatedAt,
        record.OwnerId)
    {
        LastSyncTime = record.LastSyncTime,
        LastSyncGeneration = record.LastSyncGeneration,
        UploadBaseGeneration = record.UploadBaseGeneration,
        ScopeDefinition = record.ScopeDefinition
    };

    private static string ResolveReplicaOwner(HttpContext context)
        => ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User) is { Length: > 0 } owner
            ? owner
            : throw new InvalidOperationException("An authenticated identity is required to create a replica.");

    private static bool IsReplicaOwnerOrAdmin(HttpContext context, string? ownerId)
        => ReplicaSecurity.CanAccess(
            ownerId,
            ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User),
            ServiceDataEditorAuthorization.IsAdminPrincipal(context));

    // Per-operation authorization (BH3-001/BH3-014) does NOT cleanly apply to replica write
    // access: this gate covers replica lifecycle operations (create / unregister — which are not
    // feature mutations) and replica synchronize (which carries a mix of insert/update/delete
    // edits governed by the replica registration and applied through the shared edit pipeline,
    // and whose edits are not yet parsed at this point). Authorization here is therefore the
    // coarse replica-scoped write capability rather than a single feature operation.
    private static async Task<IResult?> RequireReplicaWriteAccessV2Async(
        HttpContext context,
        MetadataV2Service service,
        IEnumerable<ReplicaLayerV2> layers,
        CancellationToken cancellationToken)
    {
        foreach (var layer in layers.DistinctBy(static layer => layer.PublicLayerId))
        {
            var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                layer.Resource,
                service,
                cancellationToken);
            if (rbacError != null)
            {
                return rbacError;
            }
        }

        return null;
    }

    // Pre-body OR-gate for replica operations: mirrors the FeatureServer pre-body mutating-access
    // gate. Coarse by design (it authorizes when ANY service resource is writable before the body
    // is read); the per-operation narrowing is applied by the primary single-verb edit surfaces,
    // not this replica capability check.
    private static async Task<IResult?> RequireAnyServiceResourceWriteAccessBeforeBodyAsync(
        HttpContext context,
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        IResult? firstError = null;
        foreach (var layer in ResolveServiceReplicaLayersV2(service, snapshot, context).DistinctBy(static layer => layer.PublicLayerId))
        {
            var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                layer.Resource,
                service,
                cancellationToken);
            if (rbacError == null)
            {
                return null;
            }

            firstError ??= rbacError;
        }

        return firstError ?? await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(
            context,
            service,
            cancellationToken);
    }

    private static GeoServicesFeature ConvertFeatureToGeoServices(Feature feature, MetadataV2Object resource, int? deliverySrid = null)
    {
        var hiddenFields = resource.HiddenSchemaFieldNames();
        var attributes = feature.Attributes
            .Where(kvp => !FeatureAttributeVisibility.IsInternalAttribute(kvp.Key)
                && !hiddenFields.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
        GeoServicesFieldConventions.CoerceTemporalAttributes(
            attributes,
            GeoServicesFieldConventions.ResolveTemporalFieldTypes(resource));

        return new GeoServicesFeature
        {
            Attributes = attributes,
            Geometry = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
                feature.Geometry,
                srid: deliverySrid ?? ResolveReplicaLayerSrid(resource),
                geometryLimits: null,
                includeZ: true,
                includeM: true)
        };
    }

    // Z and M are requested because a plain WKB read strips them, and coordinates are reprojected to the advertised spatial reference so a storage-mapped resource is not returned in its storage CRS.
    internal static FeatureQuery ReplicaGeometryQuery(FeatureQuery query, MetadataV2Object resource)
        => query with
        {
            IncludeZ = true,
            IncludeM = true,
            OutputSrid = resource.HasGeometry() ? resource.ReadSrid() : null
        };

    internal static int? ResolveReplicaLayerSrid(MetadataV2Object resource)
        => resource.HasGeometry() ? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid : null;

    internal static GeoServicesSpatialReference? CreateReplicaLayerSpatialReference(MetadataV2Object resource)
        => GeoServicesGeometryConverter.CreateSpatialReference(ResolveReplicaLayerSrid(resource));
}
