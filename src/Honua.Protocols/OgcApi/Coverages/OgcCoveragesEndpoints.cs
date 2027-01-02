// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Api.Coverages.Handlers;
using Honua.Protocols.Ogc.Api.Coverages.Models;
using Honua.Protocols.Ogc.Api.Coverages.Services;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Coverages;

public static class OgcCoveragesEndpoints
{
    public static void MapOgcCoveragesEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Discovery metadata is public by design; collection and coverage handlers enforce
        // per-collection access via LayerValidationHelpers.*WithAccessV2Async.
        var group = app.MapGroup("/ogc/coverages")
            .AllowAnonymous()
            .WithTags("OGC API - Coverages");

        MapMetadataEndpoints(group);
        MapCollectionEndpoints(group);
    }

    private static void MapMetadataEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(string.Empty, GetLandingPage)
            .WithDisplayName("Coverages API Landing Page")
            .WithName("GetCoveragesLandingPage")
            .WithSummary("Get OGC API - Coverages landing page")
            .WithDescription("The landing page provides links to the OGC API - Coverages definition and resources.")
            .Produces<LandingPage>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable)
            .CacheOutput("OgcCoveragesLandingPage")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        group.MapGet("/conformance", GetConformance)
            .WithDisplayName("Coverages API Conformance")
            .WithName("GetCoveragesConformance")
            .WithSummary("Get OGC API - Coverages conformance classes")
            .WithDescription("Returns the conformance classes implemented by the OGC API - Coverages surface.")
            .Produces<ConformanceDeclaration>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable)
            .CacheOutput("OgcCoveragesConformance")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        MapOpenApiSpecEndpoints(group);
    }

    private static void MapOpenApiSpecEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/api", GetOpenApiSpec)
            .AllowAnonymous()
            .WithDisplayName("Coverages API OpenAPI Specification Alias")
            .WithName("GetCoveragesOpenApiSpecAlias")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API - Coverages")
            .WithDescription("The OpenAPI specification describes all available OGC API - Coverages endpoints.")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .CacheOutput("OgcCoveragesOpenApi")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        group.MapGet("/openapi.json", GetOpenApiSpec)
            .AllowAnonymous()
            .WithDisplayName("Coverages API OpenAPI Specification")
            .WithName("GetCoveragesOpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API - Coverages")
            .WithDescription("The OpenAPI specification describes all available OGC API - Coverages endpoints.")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .CacheOutput("OgcCoveragesOpenApi")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);
    }

    private static void MapCollectionEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/collections", GetCollections)
            .WithDisplayName("Coverages API Collections")
            .WithName("GetCoverageCollections")
            .WithSummary("List OGC API - Coverages collections")
            .WithDescription("Lists accessible raster coverage collections.")
            .Produces<OgcCoverageCollections>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError)
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        group.MapGet("/collections/{collectionId}", GetCollection)
            .WithDisplayName("Coverages API Collection")
            .WithName("GetCoverageCollection")
            .WithSummary("Get OGC API - Coverages collection metadata")
            .WithDescription("Returns metadata for one raster coverage collection.")
            .Produces<OgcCoverageCollection>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError)
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        MapCoverageDataEndpoints(group);
    }

    private static void MapCoverageDataEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/collections/{collectionId}/schema", GetSchema)
            .AllowAnonymous()
            .WithDisplayName("Coverages API Collection Schema")
            .WithName("GetCoverageCollectionSchema")
            .WithSummary("Get field-selection schema for an OGC API - Coverages collection")
            .WithDescription("Returns a JSON Schema document describing selectable coverage bands.")
            .Produces<CoverageSchema>(StatusCodes.Status200OK, MediaTypes.SchemaJson)
            .Produces<CoverageSchema>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError)
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        // Intentionally omits WithSharedCacheClass: coverage reads accept ad-hoc spatial/subset
        // parameters (bbox, bbox-crs, subset, scale-*, resolution, datetime, properties) and
        // must not be cached verbatim in shared caches; SharedCacheGuard enforces private, no-store.
        group.MapGet("/collections/{collectionId}/coverage", GetCoverage)
            .AllowAnonymous()
            .WithDisplayName("Coverages API Collection Coverage")
            .WithName("GetCoverageCollectionCoverage")
            .WithSummary("Get coverage data for an OGC API - Coverages collection")
            .WithDescription("Returns the selected coverage as GeoTIFF or PNG for single-raster collections, or CoverageJSON by default (and GeoTIFF when negotiated) for Zarr-backed collections.")
            .Produces(StatusCodes.Status200OK, contentType: GeoTiffContentType)
            .Produces(StatusCodes.Status200OK, contentType: MediaTypes.Png)
            .Produces(StatusCodes.Status200OK, contentType: ZarrCoverageService.CoverageJsonContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private const string GeoTiffContentType = "image/tiff";

    private static IResult GetLandingPage(
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetLandingPage(context, f);

    private static IResult GetConformance(
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetConformance(context, f);

    private static Task<IResult> GetOpenApiSpec(
        HttpContext context,
        string? f,
        IWebHostEnvironment environment,
        OgcCoveragesHandler handler)
        => handler.GetOpenApiSpecAsync(context, f, environment);

    private static Task<IResult> GetCollections(
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetCollectionsAsync(context, f, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetCollection(
        string collectionId,
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetCollectionAsync(context, collectionId, f, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetSchema(
        string collectionId,
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetSchemaAsync(context, collectionId, f, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));

    private static Task<IResult> GetCoverage(
        string collectionId,
        HttpContext context,
        string? f,
        OgcCoveragesHandler handler)
        => handler.GetCoverageAsync(context, collectionId, f, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));
}
