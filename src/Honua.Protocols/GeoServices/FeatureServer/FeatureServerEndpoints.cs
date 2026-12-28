// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    public static IEndpointRouteBuilder MapFeatureServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer", (Delegate)HandleGetServiceMetadata)
            .WithDisplayName("Get FeatureServer Service Metadata")
            .WithName("GetServiceMetadata")
            .WithSummary("Get FeatureServer service metadata")
            .WithDescription("Returns metadata for a FeatureServer service including all layers")
            .WithTags("FeatureServer")
            .CacheOutput("ServiceMetadata")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<FeatureServerResponse>(200, "application/json")
            .Produces(404);

        // GSR clients (desktop clients, Python SDKs) hydrate service metadata by
        // POSTing {"f":"json"}; mirror the GET form so discovery succeeds. The POST
        // companion shares the read-only handler and is anonymous by design (access
        // is enforced by the handler via the layer access policy). It deliberately
        // omits CacheOutput/WithETag to match the existing query/identify POST
        // companions.
        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer", (Delegate)HandleGetServiceMetadata)
            .WithDisplayName("Get FeatureServer Service Metadata (POST)")
            .WithName("GetServiceMetadataPost")
            .WithSummary("Get FeatureServer service metadata using POST")
            .WithDescription("Returns metadata for a FeatureServer service including all layers")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<FeatureServerResponse>(200, "application/json")
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}", (Delegate)HandleLayerMetadata)
            .WithDisplayName("Get FeatureServer Layer Metadata")
            .WithName("GetLayerMetadata")
            .WithSummary("Get FeatureServer layer metadata")
            .WithDescription("Returns detailed layer metadata for a specific layer")
            .WithTags("FeatureServer")
            .CacheOutput("LayerMetadata")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<LayerResponse>(200, "application/json")
            .Produces(404)
            .Produces(StatusCodes.Status422UnprocessableEntity);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}", (Delegate)HandleLayerMetadata)
            .WithDisplayName("Get FeatureServer Layer Metadata (POST)")
            .WithName("GetLayerMetadataPost")
            .WithSummary("Get FeatureServer layer metadata using POST")
            .WithDescription("Returns detailed layer metadata for a specific layer")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<LayerResponse>(200, "application/json")
            .Produces(404)
            .Produces(StatusCodes.Status422UnprocessableEntity);

        MapFeatureResourceEndpoint(endpoints);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/query", HandleQueryFeaturesGet)
            .WithMetadata(GeoServicesQueryGeometryMetadata.Instance)
            .WithDisplayName("Query FeatureServer Features (GET)")
            .WithName("QueryFeaturesGet")
            .WithSummary("Query features from a FeatureServer layer using GET")
            .WithDescription("Query features with WHERE clause, spatial filters, and pagination via GET parameters")
            .WithTags("FeatureServer")
            .WithSharedCacheClass(ResponseCacheClass.FeatureQuery)
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<QueryResponse>(200, "application/json")
            .Produces(StatusCodes.Status200OK, contentType: "application/geo+json")
            .Produces(StatusCodes.Status200OK, contentType: "application/x-protobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.flatgeobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/geobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.apache.parquet")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.apache.arrow.stream")
            .Produces(400)
            .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/query", HandleQueryFeaturesPost)
            .WithMetadata(ReadOnlyRequestMetadata.Instance)
            .WithMetadata(GeoServicesQueryGeometryMetadata.Instance)
            .WithDisplayName("Query FeatureServer Features (POST)")
            .WithName("QueryFeaturesPost")
            .WithSummary("Query features from a FeatureServer layer using POST")
            .WithDescription("Query features with WHERE clause, spatial filters, and pagination via POST body")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST (mirrors the GET form); access is enforced
            // by the handler via the layer access policy.
            .AllowAnonymous()
            .Produces<QueryResponse>(200, "application/json")
            .Produces(StatusCodes.Status200OK, contentType: "application/geo+json")
            .Produces(StatusCodes.Status200OK, contentType: "application/x-protobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.flatgeobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/geobuf")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.apache.parquet")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.apache.arrow.stream")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/query", HandleServiceQueryFeaturesGet)
            .WithMetadata(GeoServicesQueryGeometryMetadata.Instance)
            .WithDisplayName("Query FeatureServer Service (GET)")
            .WithName("QueryFeatureServiceGet")
            .WithSummary("Query features from a FeatureServer service using GET")
            .WithDescription("Service-level query endpoint that returns per-layer results for the selected accessible layers")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ServiceQueryResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        // GSR services accept BOTH GET and POST for the service-level query operation;
        // clients POST large layerDefs/layers arrays that exceed URL limits.
        // The POST companion shares the read-only handler and is
        // anonymous by design (per-layer access is enforced by the handler).
        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/query", HandleServiceQueryFeaturesPost)
            .WithMetadata(ReadOnlyRequestMetadata.Instance)
            .WithMetadata(GeoServicesQueryGeometryMetadata.Instance)
            .WithDisplayName("Query FeatureServer Service (POST)")
            .WithName("QueryFeatureServicePost")
            .WithSummary("Query features from a FeatureServer service using POST")
            .WithDescription("Service-level query endpoint that returns per-layer results for the selected accessible layers")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AllowAnonymous()
            .Produces<ServiceQueryResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/generateRenderer",
                (Func<HttpContext, Task<IResult>>)HandleGenerateRenderer)
            .WithDisplayName("Generate Renderer")
            .WithName("GenerateRenderer")
            .WithSummary("Generate a renderer for a FeatureServer layer")
            .WithDescription("Generates a renderer definition based on classification parameters")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
        .Produces(400)
        .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/generateRenderer",
                (Func<HttpContext, Task<IResult>>)HandleGenerateRenderer)
            .WithDisplayName("Generate Renderer (POST)")
            .WithName("GenerateRendererPost")
            .WithSummary("Generate a renderer for a FeatureServer layer using POST")
            .WithDescription("Generates a renderer definition based on classification parameters via POST body")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR renderer POST (mirrors the GET form); access is enforced
            // by the handler via the layer access policy.
            .AllowAnonymous()
        .Produces(400)
        .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/applyEdits", HandleServiceApplyEdits)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Apply Service-Level Feature Edits")
            .WithName("ServiceApplyEdits")
            // A refused edit must be observable by clients that use only HTTP status.
            .WithMetadata(GeoServicesForbiddenHttpStatusMetadata.Instance)
            .WithSummary("Apply feature edits across multiple layers")
            .WithDescription("Apply feature edits to multiple layers in a single request including add, update, and delete operations")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ServiceLayerEditResult[]>(200, "application/json")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(400)
            .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/applyEdits", HandleApplyEdits)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Apply Feature Edits")
            .WithName("ApplyEdits")
            .WithMetadata(GeoServicesForbiddenHttpStatusMetadata.Instance)
            .WithSummary("Apply feature edits (add, update, delete)")
            .WithDescription("Apply feature edits to a layer including add, update, and delete operations")
            .WithTags("FeatureServer")
            .AllowAnonymous()
        .Produces<ApplyEditsResponse>(200, "application/json")
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(400)
        .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/addFeatures", HandleAddFeatures)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Add Features")
            .WithName("AddFeatures")
            .WithMetadata(GeoServicesForbiddenHttpStatusMetadata.Instance)
            .WithSummary("Add new features to a layer")
            .WithDescription("Adds one or more features to a layer")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ApplyEditsResponse>(200, "application/json")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(400)
            .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/updateFeatures", HandleUpdateFeatures)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Update Features")
            .WithName("UpdateFeatures")
            .WithMetadata(GeoServicesForbiddenHttpStatusMetadata.Instance)
            .WithSummary("Update existing features in a layer")
            .WithDescription("Updates one or more features in a layer")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ApplyEditsResponse>(200, "application/json")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(400)
            .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/deleteFeatures", HandleDeleteFeatures)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Delete Features")
            .WithName("DeleteFeatures")
            .WithMetadata(GeoServicesForbiddenHttpStatusMetadata.Instance)
            .WithSummary("Delete features from a layer")
            .WithDescription("Deletes one or more features from a layer")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ApplyEditsResponse>(200, "application/json")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryRelatedRecords", HandleQueryRelatedRecordsGet)
            .WithDisplayName("Query Related Records (GET)")
            .WithName("QueryRelatedRecordsGet")
            .WithSummary("Query features related to source features through a relationship using GET")
            .WithDescription("Returns features from a related layer based on relationship definitions via GET parameters")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
        .Produces<QueryRelatedRecordsResponse>(200, "application/json")
        .Produces(400)
        .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryRelatedRecords", HandleQueryRelatedRecordsPost)
            .WithDisplayName("Query Related Records (POST)")
            .WithName("QueryRelatedRecordsPost")
            .WithSummary("Query features related to source features through a relationship using POST")
            .WithDescription("Returns features from a related layer based on relationship definitions via POST body")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST; access is enforced by the handler.
            .AllowAnonymous()
        .Produces<QueryRelatedRecordsResponse>(200, "application/json")
        .Produces(400)
        .Produces(404);

        endpoints.MapGet("/tiles/{layerId:int}/{z:int}/{x:int}/{y:int}.mvt", HandleLayerTile)
            .WithDisplayName("Get MVT Tile")
            .WithName("GetMvtTile")
            .WithSummary("Get MVT (vector tile) for a layer")
            .WithDescription("Generates vector tiles using PostGIS ST_AsMVT with proper clipping and simplification")
            .WithTags("Tiles")
            .CacheOutput("MvtTile")
            .WithSharedCacheClass(ResponseCacheClass.Tile)
        .Produces<byte[]>(200, "application/vnd.mapbox-vector-tile")
        .Produces(204)
        .Produces(400)
        .Produces(404);

        // Disconnected-sync routes remain mapped so disabled deployments return the
        // canonical capability-gated response instead of masquerading as not-found.
        // Replication endpoints
        // Per-layer access checks run in ResolveReplicaLayerAccessAsync inside both handlers.
        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/replicas", HandleReplicas)
            .WithDisplayName("List Replicas")
            .WithName("Replicas")
            .WithSummary("List replicas for a feature service")
            .WithDescription("Returns registered replica metadata for the feature service")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ReplicaSummary[]>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .WithCapabilityGate("sync.offline");

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/replicas/{replicaId}", HandleReplicaInfo)
            .WithDisplayName("Get Replica Info")
            .WithName("ReplicaInfo")
            .WithSummary("Get metadata for a specific replica")
            .WithDescription("Returns replica metadata for a specific registered replica")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ReplicaInfoResponse>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .WithCapabilityGate("sync.offline");

        MapReplicaConflictReceiptEndpoint(endpoints);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/createReplica", HandleCreateReplica)
            .WithDisplayName("Create Replica")
            .WithName("CreateReplica")
            .WithSummary("Create a replica for offline use or synchronization")
            .WithDescription("Creates a replica of specified layers for offline editing and synchronization")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<CreateReplicaResponse>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .Produces(503)
            .WithCapabilityGate("sync.offline");

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/extractChanges", HandleExtractChanges)
            .WithDisplayName("Extract Changes")
            .WithName("ExtractChanges")
            .WithSummary("Extract changes since last synchronization")
            .WithDescription("Returns changes made since the last synchronization for a registered replica")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<ExtractChangesResponse>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .WithCapabilityGate("sync.offline");

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/synchronizeReplica", HandleSynchronizeReplica)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Synchronize Replica")
            .WithName("SynchronizeReplica")
            .WithSummary("Synchronize a replica with the server")
            .WithDescription("Applies edits from a replica to the server and returns server changes")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<SynchronizeReplicaResponse>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .WithCapabilityGate("sync.offline");

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/unRegisterReplica", HandleUnRegisterReplica)
            .WithDisplayName("Unregister Replica")
            .WithName("UnRegisterReplica")
            .WithSummary("Unregister a replica")
            .WithDescription("Removes a registered replica and frees associated resources")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<SuccessResponse>(200, "application/json")
            .Produces(400)
            .Produces(404)
            .WithCapabilityGate("sync.offline");
        // Maintenance/utility endpoints
        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/append", HandleServiceAppend)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Append Features (Service)")
            .WithName("ServiceAppend")
            .WithSummary("Append features to a service layer")
            .WithDescription("Bulk append features to a layer within the service")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<AppendResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/append", HandleLayerAppend)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Append Features (Layer)")
            .WithName("LayerAppend")
            .WithSummary("Append features to a specific layer")
            .WithDescription("Bulk append features to a specific layer")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<AppendResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        // calculate is a bulk field rewrite, so it is POST-only like the GeoServices REST contract
        // and every other FeatureServer edit route: a GET mapping let a cross-site
        // top-level navigation carrying a SameSite=Lax session cookie rewrite layer data, and
        // bypassed the degraded-startup write block, which only refuses unsafe methods.
        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/calculate", HandleCalculate)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithDisplayName("Calculate (POST)")
            .WithName("CalculatePost")
            .WithSummary("Calculate field values for features")
            .WithDescription("Calculates new field values using expressions for matching features")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<CalculateResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/getEstimates", HandleGetEstimates)
            .WithDisplayName("Get Estimates (Layer)")
            .WithName("GetEstimatesLayer")
            .WithSummary("Get approximate count and extent estimates for a layer")
            .WithDescription("Returns estimated feature count and spatial extent using catalog statistics")
            .WithTags("FeatureServer");

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/getEstimates", HandleServiceGetEstimates)
            .WithDisplayName("Get Estimates (Service)")
            .WithName("GetEstimatesService")
            .WithSummary("Get approximate count and extent estimates for a service")
            .WithDescription("Returns per-layer estimated feature count and spatial extent for the selected accessible layers")
            .WithTags("FeatureServer")
            .Produces<ServiceGetEstimatesResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryTopFeatures", HandleQueryTopFeaturesGet)
            .WithDisplayName("Query Top Features (GET)")
            .WithName("QueryTopFeaturesGet")
            .WithSummary("Query top features per group using GET")
            .WithDescription("Returns top N features per group based on a topFilter specification")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryTopFeatures", HandleQueryTopFeaturesPost)
            .WithDisplayName("Query Top Features (POST)")
            .WithName("QueryTopFeaturesPost")
            .WithSummary("Query top features per group using POST")
            .WithDescription("Returns top N features per group based on a topFilter specification")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryDateBins", HandleQueryDateBinsGet)
            .WithDisplayName("Query Date Bins (GET)")
            .WithName("QueryDateBinsGet")
            .WithSummary("Query features binned by date intervals using GET")
            .WithDescription("Groups features into temporal bins and returns aggregate statistics per bin")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryDateBins", HandleQueryDateBinsPost)
            .WithDisplayName("Query Date Bins (POST)")
            .WithName("QueryDateBinsPost")
            .WithSummary("Query features binned by date intervals using POST")
            .WithDescription("Groups features into temporal bins and returns aggregate statistics per bin")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/temporalExtent", (Delegate)HandleTemporalExtent)
            .WithDisplayName("Get Temporal Extent")
            .WithName("GetTemporalExtent")
            .WithSummary("Get temporal extent for a time-aware layer")
            .WithDescription("Returns deterministic min/max timestamps and selected temporal field metadata for a time-aware layer")
            .WithTags("FeatureServer")
            .CacheOutput("LayerMetadata")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<TemporalExtentResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryBins", HandleQueryBinsGet)
            .WithDisplayName("Query Bins (GET)")
            .WithName("QueryBinsGet")
            .WithSummary("Query features binned by numeric or classification intervals using GET")
            .WithDescription("Groups features into bins using various algorithms and returns aggregate statistics per bin")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryBins", HandleQueryBinsPost)
            .WithDisplayName("Query Bins (POST)")
            .WithName("QueryBinsPost")
            .WithSummary("Query features binned by numeric or classification intervals using POST")
            .WithDescription("Groups features into bins using various algorithms and returns aggregate statistics per bin")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/queryDomains", HandleQueryDomains)
            .WithDisplayName("Query Domains")
            .WithName("QueryDomains")
            .WithSummary("Query coded-value domains for the service")
            .WithDescription("Returns schema-defined domains for accessible service layers")
            .WithTags("FeatureServer")
            .Produces<QueryDomainsResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        // GSR services accept BOTH GET and POST for queryDomains; clients POST large
        // layers arrays that exceed URL limits. The POST companion
        // shares the read-only handler and is anonymous by design (per-layer access is
        // enforced by the handler).
        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/queryDomains", HandleQueryDomains)
            .WithDisplayName("Query Domains (POST)")
            .WithName("QueryDomainsPost")
            .WithSummary("Query coded-value domains for the service using POST")
            .WithDescription("Returns schema-defined domains for accessible service layers")
            .WithTags("FeatureServer")
            .AllowAnonymous()
            .Produces<QueryDomainsResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/relationships", HandleQueryRelationships)
            .WithDisplayName("Query Relationships")
            .WithName("QueryRelationships")
            .WithSummary("Query relationship metadata for a service")
            .WithDescription("Returns relationship definitions for accessible layers without exposing hidden related layers")
            .WithTags("FeatureServer")
            .Produces<QueryRelationshipsResponse>(200, "application/json")
            .Produces(400)
            .Produces(404);

        // Service-level validateSQL: the GSR canonical validateSQL is at the
        // FeatureServer service root and takes sql + sqlType (where|orderBy|expression),
        // reusing the shared SQL validation against a representative service layer. The
        // layer-level route below is retained.
        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/validateSQL", HandleServiceValidateSql)
            .WithDisplayName("Validate SQL (Service)")
            .WithName("ServiceValidateSQL")
            .WithSummary("Validate a SQL expression at the service level")
            .WithDescription("Validates a SQL string (sql parameter) of the given sqlType (where, orderBy, or expression) against the service schema and returns whether it is valid")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/validateSQL", HandleServiceValidateSql)
            .WithDisplayName("Validate SQL (Service, POST)")
            .WithName("ServiceValidateSQLPost")
            .WithSummary("Validate a SQL expression at the service level using POST")
            .WithDescription("Validates a SQL string (sql parameter) of the given sqlType (where, orderBy, or expression) against the service schema and returns whether it is valid")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR validation POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/validateSQL", HandleValidateSql)
            .WithDisplayName("Validate SQL")
            .WithName("ValidateSQL")
            .WithSummary("Validate a SQL expression")
            .WithDescription("Validates a SQL expression (sql parameter; where tolerated as an alias) against a layer schema and returns whether it is syntactically valid")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/validateSQL", HandleValidateSql)
            .WithDisplayName("Validate SQL (POST)")
            .WithName("ValidateSQLPost")
            .WithSummary("Validate a SQL expression using POST")
            .WithDescription("Validates a SQL expression (sql parameter; where tolerated as an alias) against a layer schema and returns whether it is syntactically valid")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR validation POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryH3", HandleQueryH3Get)
            .WithDisplayName("Query H3 (GET)")
            .WithName("QueryH3Get")
            .WithSummary("Query features aggregated by H3 hexagonal grid cells using GET")
            .WithDescription("Groups features into H3 cells at a configurable resolution and returns aggregate statistics per cell")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryH3", HandleQueryH3Post)
            .WithDisplayName("Query H3 (POST)")
            .WithName("QueryH3Post")
            .WithSummary("Query features aggregated by H3 hexagonal grid cells using POST")
            .WithDescription("Groups features into H3 cells at a configurable resolution and returns aggregate statistics per cell")
            .WithTags("FeatureServer")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            // Read-only GSR query POST; access is enforced by the handler.
            .AllowAnonymous();

        endpoints.MapGet("/tiles/{layerId:int}/h3/{z:int}/{x:int}/{y:int}.mvt", HandleH3Tile)
            .WithDisplayName("Get H3 MVT Tile")
            .WithName("GetH3MvtTile")
            .WithSummary("Get MVT tile containing H3 hexagonal cell boundaries")
            .WithDescription("Generates vector tiles with H3 cell boundaries and feature counts, with resolution from zoom or query parameter")
            .WithTags("Tiles")
            .CacheOutput("H3MvtTile")
            .WithSharedCacheClass(ResponseCacheClass.Tile);

        MapFeatureServerNotImplementedEndpoints(endpoints);

        return endpoints;
    }

    private static void MapFeatureResourceEndpoint(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}",
                static (string serviceId, int layerId, long featureId, HttpContext context) =>
                    GeoServicesFeatureResource.HandleAsync(
                        new GeoServicesFeatureResourceRequest(serviceId, layerId, featureId), ServiceProtocols.FeatureServer, context))
            .WithDisplayName("Get FeatureServer Feature")
            .WithName("FeatureServerFeatureResource")
            .WithSummary("Get a single feature by object id")
            .WithDescription("Returns a single feature identified by its object id from a FeatureServer layer")
            .WithTags("FeatureServer")
            .Produces(200, contentType: "application/json")
            .Produces(404);
    }
}
