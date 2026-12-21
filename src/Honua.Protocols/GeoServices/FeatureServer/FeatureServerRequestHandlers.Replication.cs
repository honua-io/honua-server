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
        // codeql[cs/linq/missed-select]: returns the first create-layer access error and does not evaluate the remaining layers
        foreach (var layer in createLayers)
        {
            var queryAccessError = queryAccess.RequireAccess(layer.Resource);
            if (queryAccessError is not null)
            {
                return queryAccessError;
            }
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
            registered = await replicaStore.RegisterAtCurrentGenerationAsync(
                record,
                cancellationToken: cancellationToken);
            dataGeneration = registered.LastSyncGeneration;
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
        }
        catch (Exception) when (registered is not null)
        {
            // The registration is committed but this request fails before returning its replica ID, so
            // the caller could never unregister it: remove it instead of leaving an orphan.
            await replicaStore.RemoveAsync(registered.ReplicaId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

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

        var data = delivery;
        if (registered is not null && data.ThroughGeneration != registered.LastSyncGeneration)
        {
            var windowed = registered with { LastSyncGeneration = data.ThroughGeneration };
            var cursorRecorded = await replicaStore.TrySetSyncStateAsync(
                windowed,
                registered.LastSyncGeneration,
                registered.UploadBaseGeneration,
                cancellationToken: cancellationToken);
            if (!cursorRecorded)
            {
                return StandardErrorHelpers.CreateConflict(
                    context,
                    $"Replica '{registered.ReplicaId}' was synchronized by a concurrent request before its initial data was recorded. Synchronize it from generation 0.");
            }
        }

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
                .Where(snapshot.IsRoutable)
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
}
