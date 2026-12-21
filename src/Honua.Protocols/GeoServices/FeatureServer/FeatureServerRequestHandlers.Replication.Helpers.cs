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
    private static readonly AuthorizationOperation[] _replicaReadOperations = [AuthorizationOperation.Query];

    private static readonly AuthorizationOperation[] _replicaWriteOperations =
        [AuthorizationOperation.Update, AuthorizationOperation.Insert, AuthorizationOperation.Delete];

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

    private static readonly string[] SyncDirections = ["download", "upload", "bidirectional"];

    // An absent syncDirection means download; any other value must name a direction exactly, so a typo is refused rather than applied as an upload.
    internal static string? NormalizeSyncDirection(string? raw)
    {
        var requested = string.IsNullOrWhiteSpace(raw) ? "download" : raw.Trim();
        return SyncDirections.FirstOrDefault(direction => direction.Equals(requested, StringComparison.OrdinalIgnoreCase));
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
