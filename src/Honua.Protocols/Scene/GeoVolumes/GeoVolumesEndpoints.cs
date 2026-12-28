// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Scene.GeoVolumes;

internal static class GeoVolumesEndpoints
{
    internal const string RootPath = "/ogc/geovolumes";
    internal const string CollectionsPath = RootPath + "/collections";
    internal const string CollectionPath = CollectionsPath + "/{collectionId}";

    private const string Tag = "OGC API 3D GeoVolumes (experimental)";
    private const string OpenApiPath = RootPath + "/openapi.json";
    private const string ConformancePath = RootPath + "/conformance";
    private const string ConformanceClassPrefix = "https://www.opengis.net/spec/ogcapi-geovolumes-1/1.0/conf/";
    private const string Oas30ConformanceClass = "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/oas30";

    private static readonly HashSet<string> MetadataQueryParameters = new(StringComparer.OrdinalIgnoreCase) { "f" };
    private static readonly IReadOnlyDictionary<string, string> OpenApiFormatParameters =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["json"] = MediaTypes.OpenApi };
    private static readonly string[] OpenApiSupportedMediaTypes = [MediaTypes.OpenApi, MediaTypes.Json];

    public static IEndpointRouteBuilder MapGeoVolumesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(RootPath, HandleGetLandingPage)
            .WithName("GeoVolumesLandingPage")
            .WithDisplayName("OGC API 3D GeoVolumes Landing Page")
            .WithSummary("Get the experimental OGC API 3D GeoVolumes landing page")
            .WithTags(Tag)
            .CacheOutput(static policy => policy.NoCache())
            .Produces<LandingPage>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        endpoints.MapGet(OpenApiPath, HandleGetApiDefinition)
            .WithName("GeoVolumesOpenApiSpec")
            .WithDisplayName("OGC API 3D GeoVolumes OpenAPI Specification")
            .WithSummary("Get the OpenAPI 3.0 definition of the experimental 3D GeoVolumes API")
            .WithTags(Tag)
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .CacheOutput(static policy => policy.NoCache())
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        endpoints.MapGet(ConformancePath, HandleGetConformance)
            .WithName("GeoVolumesConformance")
            .WithDisplayName("OGC API 3D GeoVolumes Conformance")
            .WithSummary("Get the conformance classes the 3D GeoVolumes API implements")
            .WithTags(Tag)
            .CacheOutput(static policy => policy.NoCache())
            .Produces<ConformanceDeclaration>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable);

        MapCollectionEndpoints(endpoints);
        return endpoints;
    }

    private static void MapCollectionEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(CollectionsPath, GeoVolumesHandler.ListCollectionsAsync)
            .WithName("GeoVolumesCollections")
            .WithDisplayName("OGC API 3D GeoVolumes Collections")
            .WithSummary("List the 3D containers the caller can read")
            .WithTags(Tag)
            .CacheOutput(static policy => policy.NoCache())
            .Produces<GeoVolumeCollections>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(CollectionPath, GeoVolumesHandler.GetCollectionAsync)
            .WithName("GeoVolumesCollection")
            .WithDisplayName("OGC API 3D GeoVolumes Collection")
            .WithSummary("Get one 3D container with its extent and content links")
            .WithTags(Tag)
            .CacheOutput(static policy => policy.NoCache())
            .Produces<GeoVolumeCollection>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static IResult HandleGetLandingPage(HttpContext context, string? f)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context, f, MetadataQueryParameters, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var links = OgcCoreMetadataUtilities.BuildLandingPageLinks(context, baseUrl + RootPath, outputFormat);
        links.Add(Link.Create(baseUrl + OpenApiPath, RelationTypes.ServiceDesc, MediaTypes.OpenApi, "API definition"));
        links.Add(Link.Create(baseUrl + ConformancePath, RelationTypes.Conformance, MediaTypes.Json, "Conformance declaration"));
        links.Add(Link.Create(baseUrl + CollectionsPath, RelationTypes.Data, MediaTypes.Json, "3D containers"));

        var landingPage = new LandingPage
        {
            Title = GeoVolumesOpenApiDocument.Title,
            Description = GeoVolumesOpenApiDocument.Description,
            Supports3d = true,
            Links = links.ToImmutable(),
        };

        RecordGeoVolumesResponse(context, ResolveAccessTier(context));
        return OgcCommonUtilities.FormatMetadataResponse(
            landingPage, GeoVolumesJsonContext.Default.LandingPage, outputFormat, landingPage.Title);
    }

    private static IResult HandleGetApiDefinition(HttpContext context, string? f)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, MetadataQueryParameters) is { } paramError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, paramError.Value ?? "Invalid query parameters.");
        }

        if (!OgcCommonUtilities.TryGetOutputFormat(
                f, context, OpenApiFormatParameters, OpenApiSupportedMediaTypes, MediaTypes.OpenApi, out _, out var formatError))
        {
            return OgcCommonUtilities.CreateFormatError(context, formatError);
        }

        return Results.Text(
            GeoVolumesOpenApiDocument.Build(
                BaseUrlResolver.GetBaseUrl(context) + RootPath, OgcOffsetPaging.ResolveMaxLimit(context)),
            MediaTypes.OpenApi);
    }

    private static IResult HandleGetConformance(HttpContext context, string? f)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context, f, MetadataQueryParameters, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var conformance = new ConformanceDeclaration
        {
            ConformsTo =
            [
                .. OgcConformanceUris.Common,
                Oas30ConformanceClass,
                .. ResolveConformanceClasses(new GeoVolumeCollectionProjection(context.RequestServices, baseUrl)),
            ],
            Links = OgcCoreMetadataUtilities.BuildConformanceLinks(context, baseUrl + ConformancePath, outputFormat),
        };

        RecordGeoVolumesResponse(context, ResolveAccessTier(context));
        return OgcCommonUtilities.FormatMetadataResponse(
            conformance, GeoVolumesJsonContext.Default.ConformanceDeclaration, outputFormat, "Conformance");
    }

    internal static SceneAccessTier ResolveAccessTier(HttpContext context)
        => context.User.Identity?.IsAuthenticated == true
            ? SceneAccessTier.Protected
            : SceneAccessTier.Public;

    internal static void RecordGeoVolumesResponse(HttpContext context, SceneAccessTier accessTier)
    {
        var response = context.Response;
        response.OnStarting(() =>
        {
            if (response.StatusCode == StatusCodes.Status200OK)
            {
                SceneDeliveryMetrics.RecordCacheResponse(SceneCacheSurface.GeoVolumes, SceneCacheOutcome.Bypass);
                if (response.ContentLength is > 0 and var bytes)
                {
                    SceneDeliveryMetrics.RecordEgressBytes(SceneDeliverySurface.GeoVolumes, accessTier, bytes);
                }
            }

            return Task.CompletedTask;
        });
    }

    // Core requires every container to link to an encoding, so it holds only while one can be served.
    // The i3s class also needs SceneServer to answer with the I3S media type, which it does not.
    private static ImmutableArray<string> ResolveConformanceClasses(GeoVolumeCollectionProjection projection)
        => projection switch
        {
            { ServesThreeDTiles: true } => [ConformanceClassPrefix + "core", ConformanceClassPrefix + "3d-tiles"],
            { ServesI3s: true } => [ConformanceClassPrefix + "core"],
            _ => [],
        };
}
