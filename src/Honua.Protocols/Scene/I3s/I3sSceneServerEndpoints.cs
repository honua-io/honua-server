// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Infrastructure.SharedCaching;
using Honua.Infrastructure.Validation;
using Honua.Scene;
using Honua.Scene.Assets;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Scene.I3s;

internal static partial class I3sSceneServerEndpoints
{
    private const string ScenesTag = "Scenes";
    private const string I3sContentType = "application/json";
    private const string I3sEntitlement = "serve.i3s-scene";

    // The I3S spec leaves the geometry buffer media type unspecified, so the server sends application/octet-stream the way GSR does.
    private const string I3sGeometryContentType = "application/octet-stream";

    private const string I3sAttributeContentType = "application/octet-stream";

    public static IEndpointRouteBuilder MapI3sSceneServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Canonical GeoServices REST path: a registered Enterprise scene
        // is discoverable as a GSR SceneServer under /rest/services/{id}, the
        // same addressing every other GeoServices service type uses, so the
        // catalog and GSR clients resolve it without a bespoke route.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer",
                HandleGetService)
            .WithName("GetGeoServicesSceneService")
            .WithDisplayName("Get GeoServices SceneServer Service")
            .WithSummary("Get the Esri I3S SceneServer service descriptor at the GeoServices path")
            .WithDescription("Returns the I3S SceneServer service JSON advertising the scene's 3D Object layer for ArcGIS / I3S clients at the canonical /rest/services GeoServices path. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sSceneServiceDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}",
                HandleGetLayer)
            .WithName("GetGeoServicesSceneLayer")
            .WithDisplayName("Get GeoServices SceneServer Layer")
            .WithSummary("Get the Esri I3S scene-layer descriptor at the GeoServices path")
            .WithDescription("Returns the I3S 3dSceneLayer descriptor (3D Object layer) rooted at the scene extent at the canonical /rest/services GeoServices path. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sSceneLayerDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status500InternalServerError);

        // I3S node-page traversal: a conformant SceneLayer client walks
        // the layer's HLOD tree through nodepages/{n}. Each page projects a
        // fixed-size window of the tileset node tree (MBS/OBB in index CRS,
        // lodThreshold from geometric error, child references, per-node
        // geometry/attribute resource references). Enterprise-gated.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}",
                HandleGetNodePage)
            .WithName("GetGeoServicesSceneNodePage")
            .WithDisplayName("Get GeoServices SceneServer Node Page")
            .WithSummary("Get an I3S node page projected from the scene's tileset node tree")
            .WithDescription("Returns an I3S 1.7 node page (HLOD nodes with oriented bounding boxes, LOD thresholds, parent/child references, and per-node geometry/attribute resource references) projected from the hosted scene's 3D Tiles node tree. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sNodePageDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        // I3S per-field statistics: a GSR client reads the field
        // statistics summary to drive identify, classification, and renderer
        // ranges. Served from the layer's attributeStorageInfo + tileset stats.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/statistics/{fieldKey}/0",
                HandleGetStatistics)
            .WithName("GetGeoServicesSceneStatistics")
            .WithDisplayName("Get GeoServices SceneServer Field Statistics")
            .WithSummary("Get the I3S attribute statistics summary for a scene-layer field")
            .WithDescription("Returns the I3S statistics summary (totalValuesCount, min/max, count) for one attributeStorageInfo field of a hosted scene layer, used by ArcGIS identify and classification. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sAttributeStatisticsDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        // Legacy /scenes/{id}/SceneServer routes retained as a
        // documented ALIAS of the GeoServices path above so existing clients and
        // links keep working. Both paths share the same handlers and descriptor.
        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer",
                HandleGetService)
            .WithName("GetI3sSceneService")
            .WithDisplayName("Get I3S Scene Service")
            .WithSummary("Get the Esri I3S SceneServer service descriptor for a hosted scene")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer. Returns the I3S SceneServer service JSON advertising the scene's 3D Object layer for ArcGIS / I3S clients. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sSceneServiceDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}",
                HandleGetLayer)
            .WithName("GetI3sSceneLayer")
            .WithDisplayName("Get I3S Scene Layer")
            .WithSummary("Get the Esri I3S scene-layer descriptor for a hosted scene")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}. Returns the I3S 3dSceneLayer descriptor (3D Object layer) rooted at the scene extent. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sSceneLayerDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}",
                HandleGetNodePage)
            .WithName("GetI3sSceneNodePage")
            .WithDisplayName("Get I3S Scene Node Page")
            .WithSummary("Alias of the GeoServices SceneServer node-page route")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}/nodepages/{pageId}. Returns an I3S 1.7 node page projected from the hosted scene's 3D Tiles node tree. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sNodePageDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/statistics/{fieldKey}/0",
                HandleGetStatistics)
            .WithName("GetI3sSceneStatistics")
            .WithDisplayName("Get I3S Scene Field Statistics")
            .WithSummary("Alias of the GeoServices SceneServer field-statistics route")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}/statistics/{fieldKey}/0. Returns the I3S attribute statistics summary for one scene-layer field. Enterprise edition.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces<I3sAttributeStatisticsDocument>(StatusCodes.Status200OK, contentType: I3sContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        // Persisted production resources and optional transcoder-backed hosts
        // both use the same guarded HTTP surface.
        var serviceInspector = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
        if (serviceInspector?.IsService(typeof(ISceneNodeGeometryProvider)) == true
            || serviceInspector?.IsService(typeof(II3sSceneResourceProvider)) == true)
        {
            MapNodeGeometryEndpoints(endpoints);
            MapNodeAttributeEndpoints(endpoints);
        }

        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/textures/{textureId}",
                HandleGetNodeTexture)
            .WithName("GetGeoServicesSceneNodeTexture")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/textures/{textureId}",
                HandleGetNodeTexture)
            .WithName("GetI3sSceneNodeTexture")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        return endpoints;
    }

    private static void MapNodeGeometryEndpoints(IEndpointRouteBuilder endpoints)
    {
        // The I3S Default PerAttributeArray buffer a GSR SceneLayer client draws,
        // mapped at both the GeoServices path and the legacy /scenes alias.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}",
                HandleGetNodeGeometry)
            .WithName("GetGeoServicesSceneNodeGeometry")
            .WithDisplayName("Get GeoServices SceneServer Node Geometry")
            .WithSummary("Get the Esri I3S node geometry buffer at the GeoServices path")
            .WithDescription("Returns the I3S Default PerAttributeArray node geometry binary when a production geometry provider is registered; otherwise returns 404. Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sGeometryContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}",
                HandleGetNodeGeometry)
            .WithName("GetI3sSceneNodeGeometry")
            .WithDisplayName("Get I3S Scene Node Geometry")
            .WithSummary("Get the Esri I3S node geometry buffer for a hosted scene")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}/nodes/{nodeId}/geometries/{geometryId}. Returns geometry only when a production provider is registered; otherwise returns 404. Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sGeometryContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        // Symbolic root-node geometry aliases consumed by third-party I3S 1.7/1.8 clients;
        // scene-level AccessPolicy is enforced inside HandleGetNodeGeometry.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/root/geometries/{geometryId:int}",
                HandleGetRootNodeGeometry)
            .AllowAnonymous()
            .WithName("GetGeoServicesSceneRootNodeGeometry")
            .WithDisplayName("Get GeoServices SceneServer Root Node Geometry")
            .WithSummary("Get the Esri I3S root node geometry buffer at the GeoServices path")
            .WithDescription("Returns the I3S Default PerAttributeArray root node geometry binary (symbolic alias of nodes/0/geometries/{geometryId}). Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sGeometryContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/root/geometries/{geometryId:int}",
                HandleGetRootNodeGeometry)
            .AllowAnonymous()
            .WithName("GetI3sSceneRootNodeGeometry")
            .WithDisplayName("Get I3S Scene Root Node Geometry")
            .WithSummary("Get the Esri I3S root node geometry buffer for a hosted scene")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}/nodes/root/geometries/{geometryId}. Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sGeometryContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static void MapNodeAttributeEndpoints(IEndpointRouteBuilder endpoints)
    {
        // The per-field attribute file a GSR client reads for identify. The OBJECTID
        // field is materialised from the served node geometry so attribute order matches
        // geometry order; persisted batch and structural metadata supply scalar fields.
        endpoints.MapGet(
                "/rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}",
                HandleGetNodeAttribute)
            .WithName("GetGeoServicesSceneNodeAttribute")
            .WithDisplayName("Get GeoServices SceneServer Node Attribute")
            .WithSummary("Get the Esri I3S node attribute binary file at the GeoServices path")
            .WithDescription("Returns an I3S per-field attribute binary file when geometry-backed values are available; otherwise returns 404. Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sAttributeContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}",
                HandleGetNodeAttribute)
            .WithName("GetI3sSceneNodeAttribute")
            .WithDisplayName("Get I3S Scene Node Attribute")
            .WithSummary("Get the Esri I3S node attribute binary file for a hosted scene")
            .WithDescription("Alias of /rest/services/{sceneId}/SceneServer/layers/{layerId}/nodes/{nodeId}/attributes/{fieldKey}/{attributeId}. Returns geometry-backed values only when available; otherwise returns 404. Enterprise entitlement required.")
            .WithTags(ScenesTag)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: I3sAttributeContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static Task<IResult> HandleGetService(
        string sceneId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
        => HandleAsync(sceneId, layerId: null, context, registry, cancellationToken);

    private static Task<IResult> HandleGetLayer(
        string sceneId,
        int layerId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
        => HandleAsync(sceneId, layerId, context, registry, cancellationToken);

    private static Task<IResult> HandleGetNodePage(
        string sceneId,
        int layerId,
        int pageId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
        => HandleNodePageAsync(sceneId, layerId, pageId, context, registry, cancellationToken);

    private static Task<IResult> HandleGetStatistics(
        string sceneId,
        int layerId,
        string fieldKey,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
        => HandleStatisticsAsync(sceneId, layerId, fieldKey, context, registry, cancellationToken);

    private static Task<IResult> HandleGetRootNodeGeometry(
        string sceneId,
        int layerId,
        int geometryId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
        => HandleGetNodeGeometry(sceneId, layerId, nodeId: 0, geometryId, context, registry, cancellationToken);

    private static async Task<IResult> HandleGetNodeGeometry(
        string sceneId,
        int layerId,
        int nodeId,
        int geometryId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var entitlementError = LicenseGate.RequireEntitlement(
            context, I3sEntitlement, "I3S Scene Serving");
        if (entitlementError is not null)
        {
            return entitlementError;
        }

        if (layerId != I3sSceneServiceBuilder.LayerId)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene layer was not found.");
        }

        // Each canonical content node has one Default geometry resource (id 0).
        if (geometryId != 0)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Node geometry was not found.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene was not found.");
        }

        if (scene.AccessPolicy is { } accessPolicy)
        {
            var deniedResult = AccessPolicyHelpers.RequireAccess(
                context,
                layerPolicy: accessPolicy,
                servicePolicy: null,
                scope: AccessScope.Read);
            if (deniedResult is not null)
            {
                return deniedResult;
            }
        }

        await SceneEndpoints.EnsureLocalAssetsAsync(context, scene, cancellationToken).ConfigureAwait(false);

        // Explicit transcoder-backed hosts retain their existing seam. The
        // production path serves validated persisted resources without inventing
        // buffers for absent nodes or unsupported source content.
        var provider = context.RequestServices.GetService<ISceneNodeGeometryProvider>();
        if (provider is null)
        {
            var availability = await ResolveResourcesAsync(context, scene, cancellationToken).ConfigureAwait(false);
            var resources = availability.Resources;
            if (resources?.Nodes.TryGetValue(nodeId, out var node) == true)
            {
                return BinaryResponse(context, scene, node.Geometry.Buffer, I3sGeometryContentType);
            }

            if (nodeId == 0 && resources?.RootGeometry is { } rootGeometry)
            {
                return BinaryResponse(context, scene, rootGeometry.Buffer, I3sGeometryContentType);
            }

            return ResourceNotFound(context, availability, "Node geometry is not available for this scene.");
        }

        var geometry = await provider.GetNodeGeometryAsync(scene, nodeId, cancellationToken).ConfigureAwait(false);
        if (geometry is not { } transcoded)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Node geometry is not available for this scene.");
        }

        return BinaryResponse(context, scene, transcoded.Buffer, I3sGeometryContentType);
    }

    private static async Task<IResult> HandleGetNodeAttribute(
        string sceneId,
        int layerId,
        int nodeId,
        string fieldKey,
        int attributeId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var entitlementError = LicenseGate.RequireEntitlement(
            context, I3sEntitlement, "I3S Scene Serving");
        if (entitlementError is not null)
        {
            return entitlementError;
        }

        if (layerId != I3sSceneServiceBuilder.LayerId)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene layer was not found.");
        }

        // Each canonical field has one attribute resource (id 0) per content node.
        if (attributeId != 0)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Node attribute was not found.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene was not found.");
        }

        if (scene.AccessPolicy is { } accessPolicy)
        {
            var deniedResult = AccessPolicyHelpers.RequireAccess(
                context,
                layerPolicy: accessPolicy,
                servicePolicy: null,
                scope: AccessScope.Read);
            if (deniedResult is not null)
            {
                return deniedResult;
            }
        }

        await SceneEndpoints.EnsureLocalAssetsAsync(context, scene, cancellationToken).ConfigureAwait(false);

        // The served field set is the layer descriptor's attributeStorageInfo, so
        // an attribute request can only resolve a field the descriptor advertises.
        if (UsesPersistedResources(context))
        {
            var availability = await ResolveResourcesAsync(context, scene, cancellationToken).ConfigureAwait(false);
            if (availability.Resources?.Nodes.TryGetValue(nodeId, out var node) == true && node.Attributes.TryGetValue(fieldKey, out var buffer))
            {
                return BinaryResponse(context, scene, buffer, I3sAttributeContentType);
            }

            return ResourceNotFound(context, availability, "Node attribute was not found.");
        }

        var extent = await ResolveExtentAsync(context, scene, cancellationToken).ConfigureAwait(false);
        var datasetType = await ResolveDatasetTypeAsync(context, scene, cancellationToken).ConfigureAwait(false);
        var layer = I3sSceneServiceBuilder.BuildLayer(scene, extent, datasetType, advertiseNodePages: false);
        var field = layer.AttributeStorageInfo?
            .FirstOrDefault(a => string.Equals(a.Key, fieldKey, StringComparison.Ordinal));
        if (field is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene attribute field was not found.");
        }

        // The attribute file is keyed on the same feature section the served node
        // geometry carries, so the geometry provider is the single source. A null
        // provider/geometry surfaces as a 404 rather than an empty attribute file.
        var provider = context.RequestServices.GetService<ISceneNodeGeometryProvider>();
        if (provider is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Node attributes are not available for this scene.");
        }

        var geometry = await provider.GetNodeGeometryAsync(scene, nodeId, cancellationToken).ConfigureAwait(false);
        if (geometry is not { } transcoded)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Node attributes are not available for this scene.");
        }

        var attributeBuffer = I3sAttributeBufferBuilder.Build(transcoded, field);
        if (attributeBuffer is null)
        {
            // The field is advertised but not yet materialisable from the served
            // geometry (a user-attribute field needing the deferred property-table
            // decode), so the resource honestly 404s rather than fabricating values.
            return StandardErrorHelpers.CreateNotFound(context, "Node attribute values are not available for this field.");
        }

        return BinaryResponse(context, scene, attributeBuffer, I3sAttributeContentType);
    }

    private static async Task<IResult> HandleAsync(
        string sceneId,
        int? layerId,
        HttpContext context,
        ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        var gate = await ResolveSceneAsync(sceneId, layerId, context, registry, cancellationToken)
            .ConfigureAwait(false);
        if (gate.Failure is { } failure)
        {
            return failure;
        }

        var scene = gate.Scene!;
        if (UsesPersistedResources(context))
        {
            var availability = await ResolveResourcesAsync(context, scene, cancellationToken).ConfigureAwait(false);
            var persistedType = await ResolveDatasetTypeAsync(context, scene, cancellationToken).ConfigureAwait(false);
            if (persistedType == SceneDatasetType.HostedTiles && availability.Resources is null)
            {
                return StandardErrorHelpers.CreateUnprocessableEntity(
                    context,
                    availability.UnavailableNotice ?? "This scene is not available as I3S.");
            }

            var persistedExtent = availability.Resources?.Extent
                ?? await ResolveExtentAsync(context, scene, cancellationToken).ConfigureAwait(false);
            var persistedLayer = I3sSceneServiceBuilder.BuildPersistedLayer(scene, availability, persistedType, persistedExtent);
            if (layerId is not null) { return SerializeLayer(context, scene, persistedLayer); }
            var persistedService = I3sSceneServiceBuilder.BuildService(scene, persistedExtent);
            persistedService.Layers = [persistedLayer];
            return SerializeService(context, scene, persistedService);
        }

        var extent = await ResolveExtentAsync(context, scene, cancellationToken)
            .ConfigureAwait(false);
        var datasetType = await ResolveDatasetTypeAsync(context, scene, cancellationToken)
            .ConfigureAwait(false);

        // Advertise layer.nodePages only when the tileset actually projects to
        // fetchable node pages, so a conformant client never requests a
        // node URL that 404s.
        var advertiseNodePages = I3sNodeStore.ReadNodePages(scene, cancellationToken).Pages.Count > 0;

        if (layerId is null)
        {
            var service = I3sSceneServiceBuilder.BuildService(scene, extent, datasetType, advertiseNodePages);
            return SerializeService(context, scene, service);
        }

        var layer = I3sSceneServiceBuilder.BuildLayer(scene, extent, datasetType, advertiseNodePages);
        return SerializeLayer(context, scene, layer);
    }

    private static async Task<IResult> HandleNodePageAsync(
        string sceneId,
        int layerId,
        int pageId,
        HttpContext context,
        ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        var gate = await ResolveSceneAsync(sceneId, layerId, context, registry, cancellationToken)
            .ConfigureAwait(false);
        if (gate.Failure is { } failure)
        {
            return failure;
        }

        if (pageId < 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Node page index must be non-negative.");
        }

        IReadOnlyList<I3sNodePageDocument>? pages;
        I3sSceneAvailability? availability = null;
        var notFound = "Scene node page was not found.";
        if (UsesPersistedResources(context))
        {
            availability = await ResolveResourcesAsync(context, gate.Scene!, cancellationToken).ConfigureAwait(false);
            pages = availability.Resources?.Pages;
        }
        else
        {
            var tilesetPages = I3sNodeStore.ReadNodePages(gate.Scene!, cancellationToken);
            pages = tilesetPages.Pages;
            notFound = tilesetPages.LimitExceeded ?? notFound;
        }

        if (pages is null || pageId >= pages.Count)
        {
            // No loadable tileset (descriptor-only scene) or a page index past the
            // projected node tree: a deterministic 404 rather than an empty body.
            return ResourceNotFound(context, availability, notFound);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            pages[pageId],
            I3sNodePageJsonContext.Default.I3sNodePageDocument);
        return BinaryResponse(context, gate.Scene!, bytes, I3sContentType);
    }

    private static async Task<IResult> HandleStatisticsAsync(
        string sceneId,
        int layerId,
        string fieldKey,
        HttpContext context,
        ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        var gate = await ResolveSceneAsync(sceneId, layerId, context, registry, cancellationToken)
            .ConfigureAwait(false);
        if (gate.Failure is { } failure)
        {
            return failure;
        }

        var scene = gate.Scene!;
        if (UsesPersistedResources(context))
        {
            var availability = await ResolveResourcesAsync(context, scene, cancellationToken).ConfigureAwait(false);
            if (availability.Resources?.Statistics.TryGetValue(fieldKey, out var statistics) != true)
            {
                return ResourceNotFound(context, availability, "Scene statistics field was not found.");
            }

            var persistedBytes = JsonSerializer.SerializeToUtf8Bytes(statistics,
                I3sAttributeStatisticsJsonContext.Default.I3sAttributeStatisticsDocument);
            return BinaryResponse(context, scene, persistedBytes, I3sContentType);
        }

        var extent = await ResolveExtentAsync(context, scene, cancellationToken).ConfigureAwait(false);
        var datasetType = await ResolveDatasetTypeAsync(context, scene, cancellationToken).ConfigureAwait(false);

        // The served field set is the layer descriptor's attributeStorageInfo, so
        // a statistics request can only resolve a field the descriptor advertises.
        var layer = I3sSceneServiceBuilder.BuildLayer(scene, extent, datasetType, advertiseNodePages: false);
        var field = layer.AttributeStorageInfo?
            .FirstOrDefault(a => string.Equals(a.Key, fieldKey, StringComparison.Ordinal));
        if (field is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene statistics field was not found.");
        }

        var stats = I3sSceneStatisticsBuilder.Build(scene, field, cancellationToken);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            stats,
            I3sAttributeStatisticsJsonContext.Default.I3sAttributeStatisticsDocument);
        return BinaryResponse(context, scene, bytes, I3sContentType);
    }

    private static bool UsesPersistedResources(HttpContext context) =>
        context.RequestServices.GetService<ISceneNodeGeometryProvider>() is null
        && context.RequestServices.GetService<II3sSceneResourceProvider>() is not null;

    private static async Task<I3sSceneAvailability> ResolveResourcesAsync(HttpContext context, SceneDataset scene, CancellationToken cancellationToken)
    {
        // This converter produces the 3DObject profile only. Preserve other
        // registered kinds without advertising incompatible resource buffers.
        return await ResolveDatasetTypeAsync(context, scene, cancellationToken).ConfigureAwait(false) == SceneDatasetType.HostedTiles
            ? await context.RequestServices.GetRequiredService<II3sSceneResourceProvider>()
                .GetResourcesAsync(scene, cancellationToken).ConfigureAwait(false)
            : I3sSceneAvailability.Unavailable("I3S geometry is served for hosted 3D Tiles scenes only.");
    }

    // A scene that has no I3S resources at all answers with the reason instead of naming the one missing resource.
    private static IResult ResourceNotFound(HttpContext context, I3sSceneAvailability? availability, string detail)
        => StandardErrorHelpers.CreateNotFound(context, availability?.UnavailableNotice ?? detail);

    private static async Task<IResult> HandleGetNodeTexture(
        string sceneId, int layerId, int nodeId, string textureId, HttpContext context,
        [FromServices] ISceneDatasetRegistry registry, CancellationToken cancellationToken)
    {
        var gate = await ResolveSceneAsync(sceneId, layerId, context, registry, cancellationToken).ConfigureAwait(false);
        if (gate.Failure is { } failure) { return failure; }
        if (!UsesPersistedResources(context))
        { return StandardErrorHelpers.CreateNotFound(context, "Scene node texture is not available from the selected geometry provider."); }
        var availability = await ResolveResourcesAsync(context, gate.Scene!, cancellationToken).ConfigureAwait(false);
        if (availability.Resources?.Nodes.TryGetValue(nodeId, out var node) == true && node.Textures.TryGetValue(textureId, out var texture))
        {
            return BinaryResponse(context, gate.Scene!, texture.Bytes, texture.ContentType);
        }

        return ResourceNotFound(context, availability, "Scene node texture was not found.");
    }

    private static IResult BinaryResponse(HttpContext context, SceneDataset scene, byte[] bytes, string contentType)
    {
        var cache = context.RequestServices.GetRequiredService<IOptions<OutputCacheTtlOptions>>().Value;
        var isProtected = scene.AccessPolicy?.AllowAnonymous == false || context.User.Identity?.IsAuthenticated == true;
        SceneEndpoints.SetDynamicSceneCacheHeaders(context, '"' + Convert.ToHexStringLower(SHA256.HashData(bytes)) + '"',
            cache.SceneTilesetMetadata, isProtected,
            scene.CachePolicy);
        SceneDeliveryMetrics.RecordCacheResponse(
            SceneCacheSurface.I3s,
            isProtected || scene.CachePolicy?.NoStore == true ? SceneCacheOutcome.Bypass : SceneCacheOutcome.Miss);
        SceneDeliveryMetrics.RecordEgressBytes(
            SceneDeliverySurface.I3s,
            isProtected ? SceneAccessTier.Protected : SceneAccessTier.Public,
            bytes.Length);
        return Results.Bytes(bytes, contentType);
    }

    private static async Task<SceneGateResult> ResolveSceneAsync(
        string sceneId,
        int? layerId,
        HttpContext context,
        ISceneDatasetRegistry registry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return new SceneGateResult(null, StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required."));
        }

        var entitlementError = LicenseGate.RequireEntitlement(
            context, I3sEntitlement, "I3S Scene Serving");
        if (entitlementError is not null)
        {
            return new SceneGateResult(null, entitlementError);
        }

        // Only layer 0 exists per scene; reject any other index explicitly so a
        // client probing layer ids gets a deterministic 404 rather than the
        // layer-0 body.
        if (layerId is { } requestedLayerId && requestedLayerId != I3sSceneServiceBuilder.LayerId)
        {
            return new SceneGateResult(null, StandardErrorHelpers.CreateNotFound(context, "Scene layer was not found."));
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return new SceneGateResult(null, StandardErrorHelpers.CreateNotFound(context, "Scene was not found."));
        }

        if (scene.AccessPolicy is { } accessPolicy)
        {
            var deniedResult = AccessPolicyHelpers.RequireAccess(
                context,
                layerPolicy: accessPolicy,
                servicePolicy: null,
                scope: AccessScope.Read);
            if (deniedResult is not null)
            {
                return new SceneGateResult(null, deniedResult);
            }
        }

        await SceneEndpoints.EnsureLocalAssetsAsync(context, scene, cancellationToken).ConfigureAwait(false);
        return new SceneGateResult(scene, null);
    }

    private readonly record struct SceneGateResult(SceneDataset? Scene, IResult? Failure);

    private static async Task<SceneDatasetType> ResolveDatasetTypeAsync(
        HttpContext context,
        SceneDataset scene,
        CancellationToken cancellationToken)
    {
        var registration = context.RequestServices.GetService<ISceneRegistrationService>();
        if (registration is null)
        {
            return SceneDatasetType.HostedTiles;
        }

        var record = await registration.GetBySceneIdAsync(scene.Id, cancellationToken).ConfigureAwait(false);
        return record?.DatasetType ?? SceneDatasetType.HostedTiles;
    }

    private static IResult SerializeService(HttpContext context, SceneDataset scene, I3sSceneServiceDocument service)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            service,
            I3sServingJsonContext.Default.I3sSceneServiceDocument);
        return BinaryResponse(context, scene, bytes, I3sContentType);
    }

    private static IResult SerializeLayer(HttpContext context, SceneDataset scene, I3sSceneLayerDocument layer)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            layer,
            I3sServingJsonContext.Default.I3sSceneLayerDocument);
        return BinaryResponse(context, scene, bytes, I3sContentType);
    }

    // When neither a persisted extent nor a tileset z-range is known, the vertical extent is omitted rather than advertised as 0 to 0.
    private static async Task<SceneExtent?> ResolveExtentAsync(
        HttpContext context,
        SceneDataset scene,
        CancellationToken cancellationToken)
    {
        SceneExtent? horizontal = null;
        var registration = context.RequestServices.GetService<ISceneRegistrationService>();
        if (registration is not null)
        {
            var record = await registration.GetBySceneIdAsync(scene.Id, cancellationToken).ConfigureAwait(false);
            horizontal = record?.Extent;
        }

        if (horizontal is null)
        {
            // No persisted horizontal extent: a vertical range alone is not a
            // usable fullExtent, so omit the extent entirely.
            return null;
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<TilesetVerticalRange>>();
        return await TilesetVerticalRange.TryReadAsync(scene, logger, cancellationToken).ConfigureAwait(false) is { } range
            ? horizontal with { ZMin = range.MinHeight, ZMax = range.MaxHeight }
            : horizontal;
    }
}
