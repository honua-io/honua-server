// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Api.Maps;

public static partial class OgcMapsEndpoints
{
    private static readonly ImmutableHashSet<string> MetadataQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f", "token");

    private static readonly ImmutableHashSet<string> OpenApiQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f", "token");

    private const string OgcApiMapsProtocol = "OGC-API-Maps";

    public static void MapOgcMapsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/ogc/maps")
            .WithTags("OGC API - Maps");

        MapMetadataEndpoints(group);
        MapCollectionEndpoints(group);
        MapCollectionMapEndpoints(group);
        MapDatasetMapEndpoint(group);
    }

    private static void MapMetadataEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(string.Empty, GetLandingPage)
            .WithDisplayName("Maps API Landing Page")
            .WithName("GetMapsLandingPage")
            .WithSummary("Get OGC API - Maps landing page")
            .WithDescription("The landing page provides links to the OGC API - Maps definition and related resources")
            .Produces<LandingPage>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html);
        // The landing page now describes the extent and CRS of the collections THIS
        // caller may see, so it is per-principal and must not be served from the shared
        // anonymous output cache - the same reason other principal-specific surfaces opt
        // out. The response is built from the in-memory metadata graph, so it stays cheap.

        // Core conformance endpoint
        group.MapGet("/conformance", GetConformance)
            .WithDisplayName("Maps API Conformance")
            .WithName("GetMapsConformance")
            .WithSummary("Get OGC API - Maps conformance classes")
            .WithDescription("Returns the conformance classes that the server implements from OGC API - Maps standards")
            .Produces<OgcMapsConformance>()
            .CacheOutput("OgcMapsConformance");

        group.MapGet("/openapi.json", GetOpenApiSpec)
            .WithDisplayName("Maps API OpenAPI Specification")
            .WithName("GetMapsOpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API - Maps")
            .WithDescription("The OpenAPI specification describes all available OGC API - Maps endpoints")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status404NotFound)
            .CacheOutput("OgcMapsOpenApi");
    }

    private static void MapCollectionEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/collections", GetCollections)
            .WithDisplayName("Get Maps Collections")
            .WithName("GetMapsCollections")
            .WithSummary("List accessible collections that serve maps")
            .Produces<Collections>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html);

        // Collection description - map clients read it before requesting the map
        group.MapGet("/collections/{collectionId}", GetCollection)
            .WithDisplayName("Get Maps Collection")
            .WithName("GetMapsCollection")
            .WithSummary("Describe a collection that serves maps")
            .WithDescription("Returns the collection description with its extent and map links, for every collection that serves a map")
            .Produces<CollectionInfo>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<string>(StatusCodes.Status200OK, MediaTypes.Html)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(401)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(404);

        // Map TileSets - integration with OGC API - Tiles
        group.MapGet("/collections/{collectionId}/map/tiles", GetCollectionMapTileSets)
            .WithDisplayName("Get Collection Map TileSets")
            .WithName("GetCollectionMapTileSets")
            .WithSummary("Get available map tile sets for a collection")
            .WithDescription("Returns the tile set metadata for maps generated from the specified collection")
            .Produces<TileSetsList>()
            .Produces(404);

        group.MapGet("/collections/{collectionId}/map/tiles/{tileMatrixSetId}", GetCollectionMapTileSet)
            .WithDisplayName("Get Collection Map TileSet")
            .WithName("GetCollectionMapTileSet")
            .WithSummary("Get map tile set metadata for a collection and tile matrix set")
            .WithDescription("Returns the tile set metadata for maps generated from the specified collection and tile matrix set")
            .Produces<TileSet>()
            .Produces(404);
    }

    private static void MapCollectionMapEndpoints(RouteGroupBuilder group)
    {
        // Collection maps - single collection rendering
        group.MapGet("/collections/{collectionId}/map", GetCollectionMap)
            .WithDisplayName("Get Collection Map")
            .WithName("GetCollectionMap")
            .WithSummary("Render map from a single collection")
            .WithDescription("Returns a rendered map image from the specified collection with optional styling and spatial subsetting")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status200OK, contentType: "image/tiff")
            .Produces(400)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(404);

        group.MapGet("/collections/{collectionId}/styles/{styleId}/map", GetStyledCollectionMap)
            .WithDisplayName("Get Styled Collection Map")
            .WithName("GetStyledCollectionMap")
            .WithSummary("Render a styled map from a single collection")
            .WithDescription("Returns a rendered map image from the specified collection with the requested style applied")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status200OK, contentType: "image/tiff")
            .Produces(400)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(404)
            .Produces(501);
    }

    private static void MapDatasetMapEndpoint(RouteGroupBuilder group)
    {
        // Dataset-wide maps - multiple collections
        group.MapGet("/map", GetDatasetMap)
            .WithDisplayName("Get Dataset Map")
            .WithName("GetDatasetMap")
            .WithSummary("Render map from one or more collections")
            .WithDescription("Returns a rendered map image from explicitly selected collections or, when omitted, all accessible collections")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status200OK, contentType: "image/tiff")
            .Produces(400)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(404);
    }

    private static async Task<IResult> GetLandingPage(HttpContext context, string? f)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                MetadataQueryParameters,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var (extent, supportedCrs, storageCrs) = await BuildDatasetMetadataAsync(context).ConfigureAwait(false);

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var basePath = $"{baseUrl}/ogc/maps";
        var links = OgcCoreMetadataUtilities.BuildLandingPageLinks(context, basePath, outputFormat);

        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/maps/openapi.json",
            rel: RelationTypes.ServiceDesc,
            type: MediaTypes.OpenApi,
            title: "API definition"));

        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/maps/conformance",
            rel: RelationTypes.Conformance,
            type: MediaTypes.Json,
            title: "Conformance declaration"));

        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/maps/map",
            rel: RelationTypes.Map,
            type: "image/png",
            title: "Dataset map"));

        links.Add(Link.Create(
            href: BaseUrlResolver.PreserveToken(context.Request, $"{basePath}/map"),
            rel: RegisteredMapRelation,
            type: MediaTypes.Png,
            title: "Dataset map"));
        links.Add(Link.Create(
            href: BaseUrlResolver.PreserveToken(context.Request, $"{basePath}/collections"),
            rel: RelationTypes.Data,
            type: MediaTypes.Json,
            title: "Map collections"));

        var landingPage = new LandingPage
        {
            Title = "Honua OGC API Maps",
            Description = "OGC API Maps implementation for server-rendered imagery",
            Supports3d = false,
            Extent = extent,
            Crs = supportedCrs,
            StorageCrs = storageCrs,
            Links = links.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            landingPage,
            OgcMapsJsonContext.Default.LandingPage,
            outputFormat,
            "Landing page");
    }

    private static async Task<IResult> GetConformance(
        HttpContext context,
        string? f,
        OgcMapsConformanceHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                MetadataQueryParameters,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var result = await handler.GetConformanceAsync(cancellationToken).ConfigureAwait(false);
        return OgcCommonUtilities.FormatMetadataResponse(
            result,
            OgcMapsJsonContext.Default.OgcMapsConformance,
            outputFormat,
            "Conformance");
    }

    private static async Task<IResult> GetOpenApiSpec(
        HttpContext context,
        string? f,
        IWebHostEnvironment environment)
    {
        const string fallbackSpec = """
        {
          "openapi": "3.0.3",
          "info": {
            "title": "Honua OGC API Maps",
            "description": "OGC API Maps implementation for server-rendered imagery",
            "version": "1.0.0"
          },
          "paths": {}
        }
        """;

        return await OgcCoreMetadataUtilities.GetOpenApiSpecAsync(
            context,
            f,
            environment,
            OpenApiQueryParameters,
            "ogc-maps-openapi.json",
            fallbackSpec);
    }

    private static async Task<IResult> GetCollectionMap(
        string collectionId,
        [AsParameters] OgcMapRequest request,
        HttpContext context,
        OgcMapsRenderingHandler handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var resolution = await ResolveCollectionAsync(context, collectionId, cancellationToken);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        return await handler.RenderCollectionMapAsync(resolution.Collection, request, context: context, cancellationToken);
    }

    private static async Task<(Extent? Extent, ImmutableArray<string>? Crs, string? StorageCrs)> BuildDatasetMetadataAsync(
        HttpContext context)
    {
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        var coordinateTransformService = context.RequestServices.GetService<ICoordinateTransformService>();
        if (graphProvider is null)
        {
            // Setup-only hosts map routes before a data provider is configured.
            return (null, null, null);
        }

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(OgcMapsEndpoints));

        var accessibleResources = new List<MetadataV2Object>();
        foreach (var entry in OgcMapsResourceResolver
            .EnumerateDatasetEntries(snapshot, logger, TenantScopeHelpers.ResolveRequestTenantId(context))
            .Where(static entry => OgcMapsResourceResolver.IsProtocolEnabled(
                entry.Service, entry.Source?.Publication, OgcApiMapsProtocol))
            .OrderBy(static entry => entry.LayerId))
        {
            if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, entry.Resource, entry.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, entry.Resource, cancellationToken).ConfigureAwait(false) is { } callerResource)
            {
                accessibleResources.Add(callerResource);
            }
        }

        var resources = accessibleResources.ToArray();
        if (resources.Length == 0)
        {
            return (null, null, null);
        }

        var (datasetExtent, transformUnavailable) = await OgcMapsResourceResolver.BuildDatasetExtentAsync(
            resources, coordinateTransformService, cancellationToken, snapshot).ConfigureAwait(false);

        Extent? extent = null;
        if (datasetExtent is { } bounds)
        {
            var crs84 = await OgcExtentTransformer.TryTransformExtentToCrs84Async(
                bounds.MinX,
                bounds.MinY,
                bounds.MaxX,
                bounds.MaxY,
                bounds.SpatialReference,
                coordinateTransformService!,
                cancellationToken).ConfigureAwait(false);
            transformUnavailable |= crs84 is null;
            if (crs84 is { } geographic)
            {
                extent = new Extent
                {
                    Spatial = new Honua.Protocols.Ogc.Common.SpatialExtent
                    {
                        BoundingBox = ImmutableArray.Create(ImmutableArray.Create(
                            geographic.MinLon, geographic.MinLat, geographic.MaxLon, geographic.MaxLat)),
                        Crs = SpatialReference.WGS84.ToOgcCrsUri()
                    }
                };
            }
        }

        // Advertise only what every mapped resource can serve.
        var supportedCrs = resources
            .Select(resource => (IEnumerable<string>)SpatialReference
                .Create(resource.ReadSrid() ?? SpatialReference.WGS84.Wkid).GetSupportedCrsUris())
            .Aggregate((IEnumerable<string>?)null, (common, current) => common is null
                ? current
                : common.Intersect(current, StringComparer.OrdinalIgnoreCase))
            ?.ToImmutableArray() ?? ImmutableArray<string>.Empty;
        if (transformUnavailable)
        {
            // A declared CRS84 fallback does not establish that this dataset can be
            // transformed into it, so it is withdrawn rather than advertised untruthfully.
            supportedCrs = supportedCrs
                .Where(crs => !string.Equals(crs, SpatialReference.WGS84.ToOgcCrsUri(), StringComparison.OrdinalIgnoreCase))
                .ToImmutableArray();
        }

        var storageSrids = resources
            .Select(resource => resource.Spatial?.StorageCrs?.ResolveSrid() ?? resource.ReadSrid())
            .Distinct()
            .ToArray();
        var storageCrs = storageSrids is [int storageSrid] && storageSrid != SpatialReference.WGS84.Wkid
            ? SpatialReference.Create(storageSrid).ToOgcCrsUri()
            : null;

        return (extent, supportedCrs, storageCrs);
    }

    private static async Task<IResult> GetDatasetMap(
        [AsParameters] OgcMapRequest request,
        HttpContext context,
        OgcMapsRenderingHandler handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        RequestedMapCollection[] selectedCollections = [];
        if (request.Collections is not null)
        {
            if (HasEmptyCommaSeparatedToken(request.Collections))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Valid collection IDs are required");
            }

            var collectionTokens = request.Collections.Split(',', StringSplitOptions.TrimEntries);
            if (collectionTokens.Length == 0)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Valid collection IDs are required");
            }

            if (collectionTokens.Length > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be requested at once.");
            }

            var collections = new List<RequestedMapCollection>(collectionTokens.Length);
            var invalidCollections = new List<string>();
            foreach (var token in collectionTokens)
            {
                var resolution = await ResolveCollectionAsync(context, token, cancellationToken);
                if (resolution.Error is null)
                {
                    collections.Add(resolution.Collection);
                }
                else if (IsAccessRefusal(resolution.Error))
                {
                    return resolution.Error;
                }
                else
                {
                    invalidCollections.Add(token);
                }
            }

            if (invalidCollections.Count > 0)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Collections not found: {string.Join(", ", invalidCollections)}");
            }

            if (collections.Count == 0)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Valid collection IDs are required");
            }

            selectedCollections = [.. collections.DistinctBy(static collection => collection.Source?.Publication.Metadata.Id)];
            if (selectedCollections.Length > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be requested at once.");
            }
        }

        return await handler.RenderDatasetMapAsync(selectedCollections, request, context: context, cancellationToken);
    }

    private static async Task<IResult> GetStyledCollectionMap(
        string collectionId,
        string styleId,
        [AsParameters] OgcMapRequest request,
        HttpContext context,
        OgcMapsRenderingHandler handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var resolution = await ResolveCollectionAsync(context, collectionId, cancellationToken);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        return await handler.RenderStyledMapAsync(resolution.Collection, styleId, request, context: context, cancellationToken);
    }

    private static async Task<IResult> GetCollectionMapTileSets(
        string collectionId,
        HttpContext context,
        OgcMapsTileSetHandler handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var resolution = await ResolveCollectionAsync(context, collectionId, cancellationToken);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        return await handler.GetMapTileSetsAsync(resolution.Collection, context: context, cancellationToken);
    }

    private static async Task<IResult> GetCollectionMapTileSet(
        string collectionId,
        string tileMatrixSetId,
        HttpContext context,
        OgcMapsTileSetHandler handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var resolution = await ResolveCollectionAsync(context, collectionId, cancellationToken);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        return await handler.GetMapTileSetAsync(resolution.Collection, tileMatrixSetId, context: context, cancellationToken);
    }

    private readonly record struct MapsCollectionResolution(RequestedMapCollection Collection, IResult? Error)
    {
        public MetadataV2Layer? Publication => Collection.Source?.Publication;

        public MetadataV2Object? Resource => Collection.Source?.Resource;
    }

    private static Task<MapsCollectionResolution> ResolveCollectionAsync(
        HttpContext context,
        string value,
        CancellationToken cancellationToken)
        => ResolveCollectionAsync(context, value, null, cancellationToken);

    private static async Task<MapsCollectionResolution> ResolveCollectionAsync(
        HttpContext context,
        string value,
        MetadataV2GraphSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        snapshot ??= await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        // Resolve the publication (not just the resource) so map rendering can fall back to
        // the publication-scoped storage binding. The previous implementation resolved only
        // the resource and called ResolveStorageLayerId(resource), which returns null whenever
        // the storage binding lives on the publication (or is carried as publication.LayerIndex)
        // rather than on the resource's primary binding — the shape the Postgres compat seed and
        // test fixtures produce — so every collection 404'd on Maps even though Features and Tiles
        // resolved the same id. Mirror the Features/Tiles resolution chain through the shared
        // validator, which also applies the access-policy + Maps protocol-enablement gates that
        // the resource-only path bypassed.
        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            value,
            snapshot: snapshot,
            preferExactPublicationId: true,
            requiredProtocol: ServiceProtocols.OgcApiMaps,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        // A protected collection answers with the access-policy refusal (401/403), as the
        // Features and Tiles collection routes do, so an anonymous client learns it must
        // authenticate instead of concluding the collection does not exist.
        if (!validation.IsValid && validation.ErrorResult is { } accessError && IsAccessRefusal(accessError))
        {
            return new MapsCollectionResolution(default, accessError);
        }

        if (!validation.IsValid || validation.Publication is null || validation.Resource is null)
        {
            return new MapsCollectionResolution(
                default,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{value}' not found."));
        }

        return validation.ToServiceLayer() is { StorageLayerId: { } layerId } source
            ? new MapsCollectionResolution(new RequestedMapCollection(layerId, source), null)
            : new MapsCollectionResolution(
                default,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{value}' not found."));
    }

    private static bool IsAccessRefusal(IResult result)
        => result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden };

    private static bool HasEmptyCommaSeparatedToken(string value)
        => value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
}
