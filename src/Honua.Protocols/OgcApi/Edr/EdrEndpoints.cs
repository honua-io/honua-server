// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

public static class EdrEndpoints
{
    public static void MapEdrEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Discovery metadata is public by design; collection and query handlers enforce
        // per-collection access via LayerValidationHelpers.*WithAccessV2Async.
        var group = app.MapGroup("/edr")
            .AllowAnonymous()
            .WithCapabilityGate("serve.ogc-api-edr")
            .WithTags("OGC API - EDR");

        MapMetadataEndpoints(group);
        MapApiDefinitionEndpoint(group);
        MapQueryEndpoints(group);
    }

    private static void MapMetadataEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(string.Empty, GetLandingPage)
            .WithDisplayName("EDR API Landing Page")
            .WithName("GetEdrLandingPage")
            .WithSummary("Get OGC API - EDR landing page")
            .Produces<EdrLandingPage>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        group.MapGet("/conformance", GetConformance)
            .WithDisplayName("EDR API Conformance")
            .WithName("GetEdrConformance")
            .WithSummary("Get OGC API - EDR conformance classes")
            .Produces<EdrConformance>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        group.MapGet("/collections", GetCollections)
            .WithDisplayName("EDR Collections")
            .WithName("GetEdrCollections")
            .WithSummary("List OGC API - EDR collections")
            .Produces<EdrCollections>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        group.MapGet("/collections/{collectionId}", GetCollection)
            .WithDisplayName("EDR Collection")
            .WithName("GetEdrCollection")
            .WithSummary("Get OGC API - EDR collection metadata")
            .Produces<EdrCollection>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable);
    }

    private static void MapApiDefinitionEndpoint(RouteGroupBuilder group)
    {
        group.MapGet("/openapi.json", GetOpenApiSpec)
            .WithDisplayName("EDR API OpenAPI Specification")
            .WithName("GetEdrOpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API - EDR")
            .AllowAnonymous()
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);
    }

    private static void MapQueryEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/collections/{collectionId}/position", GetPosition)
            .WithDisplayName("EDR Position Query")
            .WithName("GetEdrPosition")
            .WithSummary("EDR position (point time-series) query")
            .WithDescription("Returns a CoverageJSON time-series at coords=POINT(lon lat), or a CoverageJSON CoverageCollection with one time-series per position for coords=MULTIPOINT((lon lat),(lon lat)). Optional: datetime, parameter-name, f (CoverageJSON), crs (CRS84); any other f or crs value returns 400. Returns 204 when datetime does not intersect the collection's temporal extent.")
            .Produces(StatusCodes.Status200OK, contentType: "application/prs.coveragejson+json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable);

        group.MapGet("/collections/{collectionId}/cube", GetCube)
            .WithDisplayName("EDR Cube Query")
            .WithName("GetEdrCube")
            .WithSummary("EDR cube (area/subset) query")
            .WithDescription("Returns a CoverageJSON grid subset for bbox=minLon,minLat,maxLon,maxLat. Optional: datetime, parameter-name, resolution-x, f (CoverageJSON), crs (CRS84); any other f or crs value returns 400. Returns 204 when datetime does not intersect the collection's temporal extent.")
            .Produces(StatusCodes.Status200OK, contentType: "application/prs.coveragejson+json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable);
    }

    private static IResult GetLandingPage(HttpContext context)
        => EdrHandler.GetLandingPage(context);

    private static Task<IResult> GetOpenApiSpec(HttpContext context, IWebHostEnvironment environment)
        => EdrHandler.GetOpenApiSpecAsync(context, environment);

    private static IResult GetConformance(HttpContext context)
        => EdrHandler.GetConformance(context);

    private static Task<IResult> GetCollections(HttpContext context, EdrHandler handler)
        => handler.GetCollectionsAsync(context, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetCollection(string collectionId, HttpContext context, EdrHandler handler)
        => handler.GetCollectionAsync(context, collectionId, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetPosition(string collectionId, HttpContext context, EdrHandler handler)
        => handler.GetPositionAsync(context, collectionId, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetCube(string collectionId, HttpContext context, EdrHandler handler)
        => handler.GetCubeAsync(context, collectionId, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));
}
