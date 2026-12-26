// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Read-only GeoServices REST ImageServer surface; anonymous by design. POST
// variants of exportImage/identify/query/computeStatistics mirror the GET form
// and perform no server-side mutation. Each route group opts into
// AllowAnonymous explicitly so authorization-policy tooling can see the intent
// rather than treating it as an accidental gap.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Caching;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Primitives;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.ImageServer;

internal static class ImageServerEndpoints
{
    private const string JsonContentType = "application/json";
    private const string KmzContentType = "application/vnd.google-earth.kmz";
    private const string InlineImageFormat = "image";

    private enum ImageServerRouteScope { LayerId, ServiceId }

    private sealed class RouteSpec
    {
        public required string Name { get; init; }
        public string? ServiceName { get; init; }
        public string? DisplayName { get; init; }
        public string? ServiceDisplayName { get; init; }
        public required string Summary { get; init; }
        public string? ServiceSummary { get; init; }
        public string? Description { get; init; }
        public string? ServiceDescription { get; init; }
    }

    private sealed class LayerCall
    {
        public required int LayerId { get; init; }
        public required HttpContext Context { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public AuthorizationOperation Operation { get; init; } = AuthorizationOperation.Query;
    }

    private sealed class ServiceCall
    {
        public required string ServiceId { get; init; }
        public required HttpContext Context { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public AuthorizationOperation Operation { get; init; } = AuthorizationOperation.Query;
    }

    public static void MapImageServerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapImageServerSoapEndpoints();

        var layerGroup = app.MapGroup("/rest/services/{id:int}/ImageServer")
            .WithTags("ImageServer")
            .AllowAnonymous()
            .AddEndpointFilter(ApplyLimitsTimeoutToken);
        MapServiceCoreRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapCatalogRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapFindAndMeasureRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapAnalysisRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapRasterGeometryRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapExportTilesRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapStyleAndCubeRoutes(layerGroup, ImageServerRouteScope.LayerId);
        MapMetadataResourceRoutes(layerGroup, ImageServerRouteScope.LayerId);

        var serviceGroup = app.MapGroup("/rest/services/{serviceId:regex(^(?!\\d+$).+$)}/ImageServer")
            .WithTags("ImageServer")
            .AllowAnonymous()
            .AddEndpointFilter(ApplyLimitsTimeoutToken);
        MapServiceCoreRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapCatalogRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapFindAndMeasureRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapAnalysisRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapRasterGeometryRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapExportTilesRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapStyleAndCubeRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
        MapMetadataResourceRoutes(serviceGroup, ImageServerRouteScope.ServiceId);
    }

    private static RouteHandlerBuilder WithRouteMeta(
        this RouteHandlerBuilder builder,
        ImageServerRouteScope scope,
        RouteSpec spec)
    {
        ApplyRouteMetadata(builder, scope, spec);
        return builder;
    }

    private static RouteHandlerBuilder ProducesJson<T>(this RouteHandlerBuilder builder)
        => builder.Produces<T>(StatusCodes.Status200OK, JsonContentType).Produces(400).Produces(404);

    private static RouteHandlerBuilder ProducesJsonOrNotImplemented<T>(this RouteHandlerBuilder builder)
        => builder.ProducesJson<T>().Produces(501);

    private static void ApplyRouteMetadata(RouteHandlerBuilder builder, ImageServerRouteScope scope, RouteSpec spec)
    {
        var isService = scope == ImageServerRouteScope.ServiceId;
        var name = isService ? spec.ServiceName ?? spec.Name + "ByService" : spec.Name;
        var displayName = isService ? ResolveServiceDisplayName(spec) : spec.DisplayName;
        var summary = isService ? spec.ServiceSummary ?? spec.Summary : spec.Summary;
        var description = isService ? ResolveServiceDescription(spec) : spec.Description;

        if (displayName is not null)
        {
            builder.WithDisplayName(displayName);
        }

        builder.WithName(name).WithSummary(summary);

        if (!string.IsNullOrEmpty(description))
        {
            builder.WithDescription(description);
        }
    }

    private static string? ResolveServiceDisplayName(RouteSpec spec)
    {
        if (spec.ServiceDisplayName is not null) return spec.ServiceDisplayName;
        if (spec.DisplayName is null) return null;
        if (spec.DisplayName.EndsWith(" (GET)", StringComparison.Ordinal)) return spec.DisplayName[..^6] + " by Service (GET)";
        if (spec.DisplayName.EndsWith(" (POST)", StringComparison.Ordinal)) return spec.DisplayName[..^7] + " by Service (POST)";
        return spec.DisplayName + " by Service";
    }

    private static string? ResolveServiceDescription(RouteSpec spec)
        => spec.ServiceDescription is null
            ? spec.Description
            : spec.ServiceDescription.Length == 0 ? null : spec.ServiceDescription;

    private static void MapServiceCoreRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("", GetServiceInfoByService) : group.MapGet("", GetServiceInfo))
            .WithRouteMeta(scope, new() { Name = "GetImageServiceInfo", DisplayName = "Get Image Service Info", Summary = "Get Image Server service metadata", Description = "Returns comprehensive metadata about the image service including extent, capabilities, and raster properties", ServiceDescription = "Returns comprehensive metadata about the named image service" })
            .Produces<ImageServerServiceInfo>().Produces(404).CacheOutput("ImageServerMetadata").WithSharedCacheClass(ResponseCacheClass.MetadataDocument);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("", GetServiceInfoByService) : group.MapPost("", GetServiceInfo))
            .WithRouteMeta(scope, new() { Name = "GetImageServiceInfoPost", ServiceName = "GetImageServiceInfoByServicePost", DisplayName = "Get Image Service Info (POST)", Summary = "Get Image Server service metadata using POST", Description = "Returns comprehensive metadata about the image service including extent, capabilities, and raster properties", ServiceDescription = "Returns comprehensive metadata about the named image service" }).Produces<ImageServerServiceInfo>().Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/conf.json", GetTileCacheConfByService) : group.MapGet("/conf.json", GetTileCacheConf))
            .WithRouteMeta(scope, new() { Name = "GetImageServiceConf", DisplayName = "Get Image Service Tile Cache Configuration", Summary = "Get the tile-cache configuration document" }).Produces(200, contentType: JsonContentType).AllowAnonymous();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/exportImage", ExportImageByService) : group.MapGet("/exportImage", ExportImage))
            .WithRouteMeta(scope, new() { Name = "ExportImage", DisplayName = "Export Image", Summary = "Export rendered raster image", Description = "Exports a rendered image from the raster dataset with optional clipping, resampling, and format conversion", ServiceDescription = "" })
            .Produces<ExportImageResponse>(StatusCodes.Status200OK, JsonContentType).Produces(StatusCodes.Status200OK, contentType: "image/png").Produces(StatusCodes.Status200OK, contentType: "image/jpeg").Produces(StatusCodes.Status200OK, contentType: "image/tiff").Produces(400).Produces(404).Produces(501);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/exportImage", ExportImagePostByService) : group.MapPost("/exportImage", ExportImagePost))
            .WithRouteMeta(scope, new() { Name = "ExportImagePost", DisplayName = "Export Image (POST)", Summary = "Export rendered raster image", Description = "Exports a rendered image from the raster dataset with optional clipping, resampling, and format conversion", ServiceDescription = "" })
            .Produces<ExportImageResponse>(StatusCodes.Status200OK, JsonContentType).Produces(StatusCodes.Status200OK, contentType: "image/png").Produces(StatusCodes.Status200OK, contentType: "image/jpeg").Produces(StatusCodes.Status200OK, contentType: "image/tiff").Produces(400).Produces(404).Produces(501);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/identify", IdentifyByService) : group.MapGet("/identify", Identify))
            .WithRouteMeta(scope, new() { Name = "Identify", DisplayName = "Identify Pixel Values", Summary = "Get pixel values at a point", Description = "Returns pixel values and metadata for all bands at the specified geographic location", ServiceDescription = "" }).Produces<IdentifyResponse>().Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/identify", IdentifyPostByService) : group.MapPost("/identify", IdentifyPost))
            .WithRouteMeta(scope, new() { Name = "IdentifyPost", DisplayName = "Identify Pixel Values (POST)", Summary = "Get pixel values at a point", Description = "Returns pixel values and metadata for all bands at the specified geographic location", ServiceDescription = "" }).Produces<IdentifyResponse>().Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/tile/{level}/{row}/{col}", GetImageTileByService) : group.MapGet("/tile/{level}/{row}/{col}", GetImageTile))
            .WithRouteMeta(scope, new() { Name = "GetImageTile", DisplayName = "Get Image Tile", Summary = "Get pre-tiled image", Description = "Returns a pre-generated image tile for efficient web mapping display", ServiceDescription = "" })
            .WithSharedCacheClass(ResponseCacheClass.Tile).Produces(200, contentType: "image/png").Produces(200, contentType: "image/jpeg").Produces(200, contentType: "image/tiff").Produces(204).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/WMTS", GetWmtsByService) : group.MapGet("/WMTS", GetWmts))
            .WithRouteMeta(scope, new() { Name = "ImageServerWmts", DisplayName = "ImageServer WMTS", Summary = "OGC WMTS endpoint for ImageServer tiles", Description = "Provides bounded OGC WMTS GetCapabilities and GetTile operations over ImageServer tiles", ServiceDescription = "" })
            .Produces(200, contentType: "application/xml").Produces(200, contentType: "image/png").Produces(400, contentType: "application/xml").Produces(404).CacheOutput(policy => policy.NoCache());
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/WMTS/{**restPath}", GetWmtsRestfulByService) : group.MapGet("/WMTS/{**restPath}", GetWmtsRestful))
            .WithRouteMeta(scope, new() { Name = "ImageServerWmtsRestful", DisplayName = "ImageServer WMTS RESTful Resource", Summary = "OGC WMTS RESTful endpoint for ImageServer tiles", Description = "Provides RESTful OGC WMTS capabilities and tile resources over ImageServer tiles", ServiceDescription = "" })
            .Produces(200, contentType: "application/xml").Produces(200, contentType: "image/png").Produces(400, contentType: "application/xml").Produces(404).CacheOutput(policy => policy.NoCache());
    }

    private static void MapCatalogRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/query", QueryCatalogGetByService) : group.MapGet("/query", QueryCatalogGet))
            .WithRouteMeta(scope, new() { Name = "QueryImageCatalogGet", DisplayName = "Query Image Catalog (GET)", Summary = "Query the raster catalog with where/objectIds filters", ServiceSummary = "Query the raster catalog", Description = "Returns GeoServices REST raster catalog features for the layer with optional WHERE filtering and pagination", ServiceDescription = "" }).ProducesJson<CatalogQueryResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/query", QueryCatalogPostByService) : group.MapPost("/query", QueryCatalogPost))
            .WithRouteMeta(scope, new() { Name = "QueryImageCatalogPost", DisplayName = "Query Image Catalog (POST)", Summary = "Query the raster catalog with where/objectIds filters via POST", ServiceSummary = "Query the raster catalog", Description = "POST equivalent of the GET catalog query endpoint that accepts form/JSON bodies", ServiceDescription = "" }).WithMetadata(ReadOnlyRequestMetadata.Instance).ProducesJson<CatalogQueryResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}", GetRasterCatalogItemByService) : group.MapGet("/{rasterId:long}", GetRasterCatalogItem))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterCatalogItem", DisplayName = "Get Raster Catalog Item", Summary = "Get one raster catalog item", Description = "Returns the selected raster catalog item as an Esri feature with attributes and footprint geometry", ServiceDescription = "" }).ProducesJson<CatalogQueryFeature>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/image", GetRasterItemImageByService) : group.MapGet("/{rasterId:long}/image", GetRasterItemImage))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemImage", DisplayName = "Get Raster Item Image", Summary = "Render one raster catalog item" })
            .Produces<ExportImageResponse>(StatusCodes.Status200OK, JsonContentType).Produces(200, contentType: "image/png").Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/info", GetRasterItemInfoByService) : group.MapGet("/{rasterId:long}/info", GetRasterItemInfo))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemInfo", DisplayName = "Get Raster Item Info", Summary = "Get one raster item's storage metadata" }).ProducesJson<RasterItemInfoResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/info/keyProperties", GetRasterItemKeyPropertiesByService) : group.MapGet("/{rasterId:long}/info/keyProperties", GetRasterItemKeyProperties))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemKeyProperties", DisplayName = "Get Raster Item Key Properties", Summary = "Get one raster item's key properties" }).ProducesJson<KeyPropertiesResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/info/histograms", GetRasterItemHistogramsByService) : group.MapGet("/{rasterId:long}/info/histograms", GetRasterItemHistograms))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemHistograms", DisplayName = "Get Raster Item Histograms", Summary = "Get one raster item's band histograms" }).ProducesJson<HistogramsResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/imageSupportData", GetRasterItemImageSupportDataByService) : group.MapGet("/{rasterId:long}/imageSupportData", GetRasterItemImageSupportData))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemImageSupportData", DisplayName = "Get Raster Item Image Support Data", Summary = "Get one raster item's sensor/support data", Description = "Returns the Esri-shaped imageSupportData (sensor/camera/orientation support) for the raster item; returns a not-available response when the item carries no modeled support data", ServiceDescription = "" }).ProducesJson<RasterItemImageSupportDataResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/thumbnail", GetRasterItemThumbnailByService) : group.MapGet("/{rasterId:long}/thumbnail", GetRasterItemThumbnail))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemThumbnail", DisplayName = "Get Raster Item Thumbnail", Summary = "Render one raster item as a thumbnail image", Description = "Renders a small thumbnail of the raster item through the shared export pipeline; honours f=json for an href envelope", ServiceDescription = "" })
            .Produces<ExportImageResponse>(StatusCodes.Status200OK, JsonContentType).Produces(200, contentType: "image/png").Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/{rasterId:long}/rasterFile", GetRasterItemRasterFileByService) : group.MapGet("/{rasterId:long}/rasterFile", GetRasterItemRasterFile))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterItemRasterFile", DisplayName = "Get Raster Item Raster File", Summary = "Download one raster item's source file", Description = "Returns the source raster file when a downloadable path is available; Honua stores raster pixels in the provider and returns a precise not-available response", ServiceDescription = "" }).Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/kml/image.kmz", GetKmlByService) : group.MapGet("/kml/image.kmz", GetKml))
            .WithRouteMeta(scope, new() { Name = "GetImageServerKml", DisplayName = "Get Image Service KML", Summary = "Get the image service as an OGC KML 2.2 KMZ", Description = "Returns a KMZ carrying a GroundOverlay whose Icon references the service exportImage operation over the WGS84 service extent, mirroring the ArcGIS ImageServer KML resource", ServiceDescription = "" }).Produces(200, contentType: KmzContentType).Produces(404).Produces(500);
    }

    private static void MapFindAndMeasureRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/find", FindGetByService) : group.MapGet("/find", FindGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerFindGet", DisplayName = "Find Image Catalog Items (GET)", Summary = "Find catalog images containing a target geometry", Description = "Finds raster catalog images whose footprints contain toGeometry and returns ImageServer find candidates", ServiceDescription = "" }).ProducesJson<ImageServerFindResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/find", FindPostByService) : group.MapPost("/find", FindPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerFindPost", DisplayName = "Find Image Catalog Items (POST)", Summary = "Find catalog images containing a target geometry via POST", Description = "POST equivalent of the ArcGIS ImageServer find endpoint", ServiceDescription = "" }).ProducesJson<ImageServerFindResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/measure", MeasureGetByService) : group.MapGet("/measure", MeasureGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerMeasureGet", DisplayName = "Measure Image Service Geometry (GET)", Summary = "Measure image-service geometry", Description = "ArcGIS ImageServer measure contract for Basic map-space point, distance, area, perimeter, and centroid measurements", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerMeasureResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/measure", MeasurePostByService) : group.MapPost("/measure", MeasurePost))
            .WithRouteMeta(scope, new() { Name = "ImageServerMeasurePost", DisplayName = "Measure Image Service Geometry (POST)", Summary = "Measure image-service geometry via POST", Description = "POST equivalent of the ArcGIS ImageServer measure endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerMeasureResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computeStatisticsHistograms", ComputeStatisticsHistogramsGetByService) : group.MapGet("/computeStatisticsHistograms", ComputeStatisticsHistogramsGet))
            .WithRouteMeta(scope, new() { Name = "ComputeStatisticsHistogramsGet", DisplayName = "Compute Statistics Histograms (GET)", Summary = "Compute per-band statistics and histograms", Description = "ArcGIS ImageServer computeStatisticsHistograms contract. Requires geometry and geometryType; returns per-band statistics and histograms for the rasters intersecting the AOI.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeStatisticsHistogramsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computeStatisticsHistograms", ComputeStatisticsHistogramsPostByService) : group.MapPost("/computeStatisticsHistograms", ComputeStatisticsHistogramsPost))
            .WithRouteMeta(scope, new() { Name = "ComputeStatisticsHistogramsPost", DisplayName = "Compute Statistics Histograms (POST)", Summary = "Compute per-band statistics and histograms via POST", ServiceSummary = "Compute per-band statistics and histograms", Description = "POST equivalent of the ArcGIS ImageServer computeStatisticsHistograms endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeStatisticsHistogramsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computeHistograms", ComputeHistogramsGetByService) : group.MapGet("/computeHistograms", ComputeHistogramsGet))
            .WithRouteMeta(scope, new() { Name = "ComputeHistogramsGet", DisplayName = "Compute Histograms (GET)", Summary = "Compute per-band histograms", Description = "ArcGIS ImageServer computeHistograms contract. Requires geometry and geometryType; returns per-band histograms for the rasters intersecting the AOI.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeHistogramsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computeHistograms", ComputeHistogramsPostByService) : group.MapPost("/computeHistograms", ComputeHistogramsPost))
            .WithRouteMeta(scope, new() { Name = "ComputeHistogramsPost", DisplayName = "Compute Histograms (POST)", Summary = "Compute per-band histograms via POST", ServiceSummary = "Compute per-band histograms", Description = "POST equivalent of the ArcGIS ImageServer computeHistograms endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeHistogramsResponse>();
    }

    private static void MapAnalysisRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/getSamples", GetSamplesGetByService) : group.MapGet("/getSamples", GetSamplesGet))
            .WithRouteMeta(scope, new() { Name = "GetSamplesGet", DisplayName = "Get Samples (GET)", Summary = "Sample pixel values at points", Description = "ArcGIS ImageServer getSamples contract. Returns sampled pixel values at the points of (or vertices along) the supplied geometry.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<GetSamplesResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/getSamples", GetSamplesPostByService) : group.MapPost("/getSamples", GetSamplesPost))
            .WithRouteMeta(scope, new() { Name = "GetSamplesPost", DisplayName = "Get Samples (POST)", Summary = "Sample pixel values at points via POST", ServiceSummary = "Sample pixel values at points", Description = "POST equivalent of the ArcGIS ImageServer getSamples endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<GetSamplesResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computeCacheInfo", ComputeCacheInfoGetByService) : group.MapGet("/computeCacheInfo", ComputeCacheInfoGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeCacheInfoGet", DisplayName = "Compute Cache Info (GET)", Summary = "Compute image cache metadata", Description = "Returns ImageServer cache metadata for the dynamic raster layer. Honua omits tileInfo until a raster tile cache is configured.", ServiceDescription = "" }).ProducesJson<ComputeCacheInfoResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computeCacheInfo", ComputeCacheInfoPostByService) : group.MapPost("/computeCacheInfo", ComputeCacheInfoPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeCacheInfoPost", DisplayName = "Compute Cache Info (POST)", Summary = "Compute image cache metadata via POST", Description = "POST equivalent of the ArcGIS ImageServer computeCacheInfo endpoint", ServiceDescription = "" }).ProducesJson<ComputeCacheInfoResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computePixelLocation", ComputePixelLocationGetByService) : group.MapGet("/computePixelLocation", ComputePixelLocationGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputePixelLocationGet", DisplayName = "Compute Pixel Location (GET)", Summary = "Convert map points to raster pixel locations", Description = "ArcGIS ImageServer computePixelLocation contract. Returns pixel column/row coordinates for point geometries using the raster geotransform.", ServiceDescription = "" }).ProducesJson<ComputePixelLocationResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computePixelLocation", ComputePixelLocationPostByService) : group.MapPost("/computePixelLocation", ComputePixelLocationPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputePixelLocationPost", DisplayName = "Compute Pixel Location (POST)", Summary = "Convert map points to raster pixel locations via POST", Description = "POST equivalent of the ArcGIS ImageServer computePixelLocation endpoint", ServiceDescription = "" }).ProducesJson<ComputePixelLocationResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/queryBoundary", QueryBoundaryGetByService) : group.MapGet("/queryBoundary", QueryBoundaryGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerQueryBoundaryGet", DisplayName = "Query Boundary (GET)", Summary = "Query the aggregate raster boundary", Description = "Returns the aggregate raster footprint boundary and approximate area for the ImageServer layer.", ServiceDescription = "" }).ProducesJson<QueryBoundaryResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/queryBoundary", QueryBoundaryPostByService) : group.MapPost("/queryBoundary", QueryBoundaryPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerQueryBoundaryPost", DisplayName = "Query Boundary (POST)", Summary = "Query the aggregate raster boundary via POST", Description = "POST equivalent of the ArcGIS ImageServer queryBoundary endpoint", ServiceDescription = "" }).ProducesJson<QueryBoundaryResponse>();
    }

    private static void MapRasterGeometryRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/project", ProjectGetByService) : group.MapGet("/project", ProjectGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerProjectGet", DisplayName = "Project Image Service Geometries (GET)", Summary = "Project geometries", Description = "ArcGIS ImageServer project contract. Reprojects Esri JSON geometries between supported spatial references.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerProjectResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/project", ProjectPostByService) : group.MapPost("/project", ProjectPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerProjectPost", DisplayName = "Project Image Service Geometries (POST)", Summary = "Project geometries via POST", Description = "POST equivalent of the ArcGIS ImageServer project endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerProjectResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computeTiePoints", ComputeTiePointsGetByService) : group.MapGet("/computeTiePoints", ComputeTiePointsGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeTiePointsGet", DisplayName = "Compute Tie Points (GET)", Summary = "Compute tie points from pre-registered control points", Description = "ArcGIS ImageServer computeTiePoints contract. Passes through pre-registered control points / GCPs modeled on the raster; automatic feature matching is not supported and returns 501 when no control points exist.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerComputeTiePointsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computeTiePoints", ComputeTiePointsPostByService) : group.MapPost("/computeTiePoints", ComputeTiePointsPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeTiePointsPost", DisplayName = "Compute Tie Points (POST)", Summary = "Compute tie points from pre-registered control points via POST", Description = "POST equivalent of the ArcGIS ImageServer computeTiePoints endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ImageServerComputeTiePointsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/calculateVolume", CalculateVolumeGetByService) : group.MapGet("/calculateVolume", CalculateVolumeGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerCalculateVolumeGet", DisplayName = "Calculate Volume (GET)", Summary = "Calculate cut/fill volumes over an area of interest", Description = "ArcGIS ImageServer calculateVolume contract. Integrates the layer's DEM surface against a constant base plane (baseType=0, constantZ) over each polygon/envelope AOI, returning cut/fill volumes, surface area, and elevation statistics; returns 501 when no DEM is modeled.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<CalculateVolumeResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/calculateVolume", CalculateVolumePostByService) : group.MapPost("/calculateVolume", CalculateVolumePost))
            .WithRouteMeta(scope, new() { Name = "ImageServerCalculateVolumePost", DisplayName = "Calculate Volume (POST)", Summary = "Calculate cut/fill volumes over an area of interest via POST", Description = "POST equivalent of the ArcGIS ImageServer calculateVolume endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<CalculateVolumeResponse>();
    }

    private static void MapExportTilesRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/estimateExportTilesSize", EstimateExportTilesSizeGetByService) : group.MapGet("/estimateExportTilesSize", EstimateExportTilesSizeGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerEstimateExportTilesSizeGet", DisplayName = "Estimate Image Service Export Tiles Size (GET)", Summary = "Estimate tile archive size", Description = "Estimates WebMercatorQuad tile count and ZIP archive size for an ImageServer exportTiles request", ServiceDescription = "" }).ProducesJson<ImageServerExportTilesEstimateResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/estimateExportTilesSize", EstimateExportTilesSizePostByService) : group.MapPost("/estimateExportTilesSize", EstimateExportTilesSizePost))
            .WithRouteMeta(scope, new() { Name = "ImageServerEstimateExportTilesSizePost", DisplayName = "Estimate Image Service Export Tiles Size (POST)", Summary = "Estimate tile archive size via POST", Description = "POST equivalent of the ArcGIS ImageServer estimateExportTilesSize endpoint", ServiceDescription = "" }).ProducesJson<ImageServerExportTilesEstimateResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/exportTiles", ExportTilesGetByService) : group.MapGet("/exportTiles", ExportTilesGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerExportTilesGet", DisplayName = "Export Image Service Tiles (GET)", Summary = "Export image tiles", Description = "Exports bounded WebMercatorQuad image tiles as a ZIP archive written through configured cloud file storage", ServiceDescription = "" })
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get, HttpMethods.Post])).ProducesJson<ImageServerExportTilesResponse>().Produces(503);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/exportTiles", ExportTilesPostByService) : group.MapPost("/exportTiles", ExportTilesPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerExportTilesPost", DisplayName = "Export Image Service Tiles (POST)", Summary = "Export image tiles via POST", Description = "POST equivalent of the ArcGIS ImageServer exportTiles endpoint", ServiceDescription = "" }).ProducesJson<ImageServerExportTilesResponse>().Produces(503);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/jobs/{jobId}", ExportTilesJobStatusByService) : group.MapGet("/jobs/{jobId}", ExportTilesJobStatus))
            .WithRouteMeta(scope, new() { Name = "ImageServerExportTilesJobStatus", Summary = "Get async exportTiles job status" })
            .Produces<ImageServerExportTilesJobStatusResponse>(StatusCodes.Status200OK, JsonContentType).Produces(404).Produces(503);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/jobs/{jobId}/cancel", ExportTilesJobCancelByService) : group.MapPost("/jobs/{jobId}/cancel", ExportTilesJobCancel))
            .WithRouteMeta(scope, new() { Name = "ImageServerExportTilesJobCancel", Summary = "Cancel an async exportTiles job" }).ProducesJson<ImageServerExportTilesJobStatusResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/jobs/{jobId}/results/out_service_url", ExportTilesJobResultByService) : group.MapGet("/jobs/{jobId}/results/out_service_url", ExportTilesJobResult))
            .WithRouteMeta(scope, new() { Name = "ImageServerExportTilesJobResult", Summary = "Get async exportTiles job result package URL" }).ProducesJson<ImageServerExportTilesJobResultResponse>();
    }

    private static void MapStyleAndCubeRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/keyProperties", KeyPropertiesGetByService) : group.MapGet("/keyProperties", KeyPropertiesGet))
            .WithRouteMeta(scope, new() { Name = "GetKeyProperties", DisplayName = "Get Key Properties", Summary = "Get raster key properties", Description = "ArcGIS ImageServer keyProperties contract. Returns per-band properties, data type, band count, and NoData for the layer's primary raster.", ServiceDescription = "" }).Produces<KeyPropertiesResponse>(StatusCodes.Status200OK, JsonContentType).Produces(404);
        // Client SDKs request keyProperties and legend by POST; without these mirrors they receive a 405.
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/keyProperties", KeyPropertiesPostByService) : group.MapPost("/keyProperties", KeyPropertiesPost))
            .WithRouteMeta(scope, new() { Name = "GetKeyPropertiesPost", ServiceName = "GetKeyPropertiesByServicePost", DisplayName = "Get Key Properties (POST)", Summary = "Get raster key properties using POST", Description = "POST equivalent of the ArcGIS ImageServer keyProperties endpoint", ServiceDescription = "" }).Produces<KeyPropertiesResponse>(StatusCodes.Status200OK, JsonContentType).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/legend", GetLegendByService) : group.MapGet("/legend", GetLegend))
            .WithRouteMeta(scope, new() { Name = "GetImageServerLegend", DisplayName = "Get Image Server Legend", Summary = "Get raster legend swatches", Description = "Returns GeoServices REST legend swatches or a composed PNG with f=png for the layer's primary raster", ServiceDescription = "" })
            .Produces<LegendResponse>(StatusCodes.Status200OK, JsonContentType).Produces(StatusCodes.Status200OK, contentType: "image/png").Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/legend", GetLegendPostByService) : group.MapPost("/legend", GetLegendPost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerLegendPost", ServiceName = "GetImageServerLegendByServicePost", DisplayName = "Get Image Server Legend (POST)", Summary = "Get raster legend swatches using POST", Description = "POST equivalent of the ArcGIS ImageServer legend endpoint" })
            .Produces<LegendResponse>(StatusCodes.Status200OK, JsonContentType).Produces(StatusCodes.Status200OK, contentType: "image/png").Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/colormap", GetColormapByService) : group.MapGet("/colormap", GetColormap))
            .WithRouteMeta(scope, new() { Name = "GetImageServerColormap", DisplayName = "Get Image Server Colormap", Summary = "Get the active renderer's colormap", Description = "Returns the Esri-shaped colormap resource ([value, r, g, b] stops) when the renderingRule resolves a colormap; returns a not-available response otherwise", ServiceDescription = "" }).ProducesJson<ColormapResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/colormap", GetColormapPostByService) : group.MapPost("/colormap", GetColormapPost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerColormapPost", ServiceName = "GetImageServerColormapByServicePost", DisplayName = "Get Image Server Colormap (POST)", Summary = "Get the active renderer's colormap using POST", Description = "POST equivalent of the ImageServer colormap resource" }).ProducesJson<ColormapResourceResponse>();
        // The raster-function analyzer stays unexposed: /computeClass is not part of the ImageServer contract.
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/computeClassStatistics", ComputeClassStatisticsGetByService) : group.MapGet("/computeClassStatistics", ComputeClassStatisticsGet))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeClassStatisticsGet", DisplayName = "Compute Class Statistics (GET)", Summary = "Compute class statistics signatures", Description = "ArcGIS ImageServer computeClassStatistics contract. Requires classDescriptions; returns per-class count, per-band mean, band summaries, and a covariance signature computed over each class training AOI.", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeClassStatisticsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/computeClassStatistics", ComputeClassStatisticsPostByService) : group.MapPost("/computeClassStatistics", ComputeClassStatisticsPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerComputeClassStatisticsPost", DisplayName = "Compute Class Statistics (POST)", Summary = "Compute class statistics signatures via POST", ServiceSummary = "Compute class statistics signatures", Description = "POST equivalent of the ArcGIS ImageServer computeClassStatistics endpoint", ServiceDescription = "" }).ProducesJsonOrNotImplemented<ComputeClassStatisticsResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/multidimensionalInfo", GetMultidimensionalInfoByService) : group.MapGet("/multidimensionalInfo", GetMultidimensionalInfo))
            .WithRouteMeta(scope, new() { Name = "ImageServerMultidimensionalInfoGet", DisplayName = "Get Multidimensional Info (GET)", Summary = "Get multidimensional variables and dimensions", Description = "Returns the Esri multidimensionalInfo document (variables with dimensions) for a multidimensional raster; returns an empty variables array when the layer is not multidimensional", ServiceDescription = "" }).ProducesJson<MultidimensionalInfoResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/multidimensionalInfo", GetMultidimensionalInfoPostByService) : group.MapPost("/multidimensionalInfo", GetMultidimensionalInfoPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerMultidimensionalInfoPost", DisplayName = "Get Multidimensional Info (POST)", Summary = "Get multidimensional variables and dimensions via POST", Description = "POST equivalent of the ArcGIS ImageServer multidimensionalInfo endpoint", ServiceDescription = "" }).ProducesJson<MultidimensionalInfoResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/slices", GetSlicesByService) : group.MapGet("/slices", GetSlices))
            .WithRouteMeta(scope, new() { Name = "ImageServerSlicesGet", DisplayName = "Get Multidimensional Slices (GET)", Summary = "Get the discrete multidimensional slices", Description = "Returns the Esri slices document for a multidimensional raster; returns an empty slices array when the layer is not multidimensional or its dimension values are not enumerable", ServiceDescription = "" }).ProducesJson<SlicesResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/slices", GetSlicesPostByService) : group.MapPost("/slices", GetSlicesPost))
            .WithRouteMeta(scope, new() { Name = "ImageServerSlicesPost", DisplayName = "Get Multidimensional Slices (POST)", Summary = "Get the discrete multidimensional slices via POST", Description = "POST equivalent of the ArcGIS ImageServer slices endpoint", ServiceDescription = "" }).ProducesJson<SlicesResponse>();
    }

    private static void MapMetadataResourceRoutes(RouteGroupBuilder group, ImageServerRouteScope scope)
    {
        // Client SDKs hydrate these read-only resources by GET or by POST.
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/statistics", GetStatisticsResourceByService) : group.MapGet("/statistics", GetStatisticsResource))
            .WithRouteMeta(scope, new() { Name = "GetImageServerStatistics", DisplayName = "Get Raster Statistics", Summary = "Get per-band raster statistics", Description = "Returns Esri-shaped per-band statistics for the layer's primary raster or resolved mosaic", ServiceDescription = "" }).ProducesJson<StatisticsResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/statistics", GetStatisticsResourcePostByService) : group.MapPost("/statistics", GetStatisticsResourcePost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerStatisticsPost", ServiceName = "GetImageServerStatisticsByServicePost", DisplayName = "Get Raster Statistics (POST)", Summary = "Get per-band raster statistics via POST" }).ProducesJson<StatisticsResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/histograms", GetHistogramsResourceByService) : group.MapGet("/histograms", GetHistogramsResource))
            .WithRouteMeta(scope, new() { Name = "GetImageServerHistograms", DisplayName = "Get Raster Histograms", Summary = "Get per-band raster histograms", Description = "Returns Esri-shaped per-band histograms for the layer's primary raster or resolved mosaic", ServiceDescription = "" }).ProducesJson<HistogramsResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/histograms", GetHistogramsResourcePostByService) : group.MapPost("/histograms", GetHistogramsResourcePost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerHistogramsPost", ServiceName = "GetImageServerHistogramsByServicePost", DisplayName = "Get Raster Histograms (POST)", Summary = "Get per-band raster histograms via POST" }).ProducesJson<HistogramsResourceResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/rasterAttributeTable", GetRasterAttributeTableResourceByService) : group.MapGet("/rasterAttributeTable", GetRasterAttributeTableResource))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterAttributeTable", DisplayName = "Get Raster Attribute Table", Summary = "Get the raster value attribute table", Description = "Returns the Esri-shaped raster attribute table; continuous rasters return the canonical schema with no rows", ServiceDescription = "" }).ProducesJson<RasterAttributeTableResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/rasterAttributeTable", GetRasterAttributeTableResourcePostByService) : group.MapPost("/rasterAttributeTable", GetRasterAttributeTableResourcePost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterAttributeTablePost", ServiceName = "GetImageServerRasterAttributeTableByServicePost", DisplayName = "Get Raster Attribute Table (POST)", Summary = "Get the raster value attribute table via POST" }).ProducesJson<RasterAttributeTableResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapGet("/rasterFunctionInfos", GetRasterFunctionInfosResourceByService) : group.MapGet("/rasterFunctionInfos", GetRasterFunctionInfosResource))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterFunctionInfos", DisplayName = "Get Raster Function Infos", Summary = "List the raster functions the service can apply", Description = "Returns Esri-shaped rasterFunctionInfos advertising the raster functions accepted through renderingRule", ServiceDescription = "" }).ProducesJson<RasterFunctionInfosResponse>();
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/rasterFunctionInfos", GetRasterFunctionInfosResourcePostByService) : group.MapPost("/rasterFunctionInfos", GetRasterFunctionInfosResourcePost))
            .WithRouteMeta(scope, new() { Name = "GetImageServerRasterFunctionInfosPost", ServiceName = "GetImageServerRasterFunctionInfosByServicePost", DisplayName = "Get Raster Function Infos (POST)", Summary = "List the raster functions the service can apply via POST" }).ProducesJson<RasterFunctionInfosResponse>();
    }

    // Handler-bound arguments are replaced with the per-request timeout token, because minimal APIs would otherwise ignore the configured request timeout.
    private static ValueTask<object?> ApplyLimitsTimeoutToken(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var timeoutToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(invocationContext.HttpContext);
        for (var i = 0; i < invocationContext.Arguments.Count; i++)
        {
            if (invocationContext.Arguments[i] is CancellationToken)
            {
                invocationContext.Arguments[i] = timeoutToken;
            }
        }

        return next(invocationContext);
    }

    private static async Task<IResult> GetServiceInfo(
        int id,
        string? f,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetServiceInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetServiceInfoByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetServiceInfo(resolution.LayerId, f, context, handler, cancellationToken));

    // On a real GSR ImageServer, `…/ImageServer/conf.json` returns the SAME
    // service-descriptor document as `…/ImageServer?f=json` (verified against a
    // public GSR ImageServer: conf.json yields the extent/
    // spatialReference/… service info, not a tile-cache schema). The GSR
    // Maps SDK for .NET native runtime reads this while loading an
    // ImageServiceRaster; a 404 here makes LoadAsync fail with
    // "could not read configuration data". Serve the service descriptor (always
    // JSON, the runtime does not send f=json) so the dynamic load proceeds.
    private static async Task<IResult> GetTileCacheConf(
        int id,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetServiceInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetTileCacheConfByService(
        string serviceId,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetTileCacheConf(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetMultidimensionalInfo(
        int id,
        string? f,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetMultidimensionalInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetMultidimensionalInfoByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetMultidimensionalInfo(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetMultidimensionalInfoPost(
        int id,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return await GetMultidimensionalInfo(id, ImageServerRequestValues.GetString(merged, "f"), context, handler, cancellationToken);
    }

    private static Task<IResult> GetMultidimensionalInfoPostByService(
        string serviceId,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetMultidimensionalInfoPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetSlices(
        int id,
        string? f,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetSlicesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetSlicesByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSlices(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetSlicesPost(
        int id,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return await GetSlices(id, ImageServerRequestValues.GetString(merged, "f"), context, handler, cancellationToken);
    }

    private static Task<IResult> GetSlicesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSlicesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExportImage(
        int id,
        [AsParameters] ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteExportImageAsync(id, request, context, handler, cancellationToken);

    private static Task<IResult> ExportImageByService(
        string serviceId,
        [AsParameters] ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportImageAsync(
            resolution.LayerId,
            request,
            context,
            handler,
            cancellationToken,
            resolution.PublicationId));

    private sealed class ExportImagePostCall
    {
        public required int LayerId { get; init; }
        public required HttpContext Context { get; init; }
        public required ImageServerExportHandler Handler { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public string? PublicationId { get; init; }
    }

    private static Task<IResult> ExportImagePost(
        int id,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteExportImagePostAsync(new()
        {
            LayerId = id,
            Context = context,
            Handler = handler,
            CancellationToken = cancellationToken
        });

    private static Task<IResult> ExportImagePostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportImagePostAsync(new()
            {
                LayerId = resolution.LayerId,
                Context = context,
                Handler = handler,
                CancellationToken = cancellationToken,
                PublicationId = resolution.PublicationId
            }));

    private static async Task<IResult> ExecuteExportImagePostAsync(ExportImagePostCall call)
    {
        var bodyValues = await ReadPostValuesAsync(call.Context, call.CancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var request = CreateExportImageRequest(MergeQueryAndBodyValues(call.Context, bodyValues.Values!));
        return await ExecuteExportImageAsync(
            call.LayerId,
            request,
            call.Context,
            call.Handler,
            call.CancellationToken,
            call.PublicationId);
    }

    private static async Task<IResult> ExecuteExportImageAsync(
        int id,
        ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken,
        string? publicationId = null)
    {
        if (!IsSupportedExportResponseFormat(request.F))
        {
            return CreateUnsupportedExportFormatResult(context);
        }

        if (publicationId is null)
        {
            var resolution = await ResolveImageLayerAsync(
                id,
                context,
                cancellationToken,
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export);
            if (resolution.ErrorResult is not null)
            {
                return resolution.ErrorResult;
            }

            id = resolution.LayerId;
            publicationId = resolution.PublicationId;
        }

        return await handler.ExportImageAsync(
            context,
            id,
            request,
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static async Task<IResult> Identify(
        int id,
        [AsParameters] IdentifyRequest request,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteIdentifyAsync(id, request, context, handler, cancellationToken);

    private static Task<IResult> IdentifyByService(
        string serviceId,
        [AsParameters] IdentifyRequest request,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteIdentifyAsync(resolution.LayerId, request, context, handler, cancellationToken));

    private static async Task<IResult> IdentifyPost(
        int id,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var request = CreateIdentifyRequest(MergeQueryAndBodyValues(context, bodyValues.Values!));
        return await ExecuteIdentifyAsync(id, request, context, handler, cancellationToken);
    }

    private static Task<IResult> IdentifyPostByService(
        string serviceId,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => IdentifyPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExecuteIdentifyAsync(
        int id,
        IdentifyRequest request,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken)
    {
        if (!IsSupportedJsonResponseFormat(request.F))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.IdentifyAsync(context, id, request, cancellationToken);
    }

    private static async Task<IResult> QueryCatalogGet(
        int id,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.QueryCatalogAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> QueryCatalogGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryCatalogGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryCatalogPost(
        int id,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        return await handler.QueryCatalogAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> QueryCatalogPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryCatalogPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterCatalogItem(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetCatalogItemAsync(context, id, rasterId, cancellationToken);
    }

    private static Task<IResult> GetRasterCatalogItemByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterCatalogItem(
            resolution.LayerId,
            rasterId,
            f,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> GetRasterItemImage(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteRasterItemImageAsync(
            id, rasterId, context, handler, publicationId: null, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemImageAsync(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        if (publicationId is null)
        {
            var resolution = await ResolveImageLayerAsync(
                id,
                context,
                cancellationToken,
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export);
            if (resolution.ErrorResult is not null)
            {
                return resolution.ErrorResult;
            }

            id = resolution.LayerId;
            publicationId = resolution.PublicationId;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.ExportImageAsync(
            context,
            id,
            CreateRasterItemImageRequest(values, rasterId),
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static Task<IResult> GetRasterItemImageByService(
        string serviceId,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteRasterItemImageAsync(
            resolution.LayerId,
            rasterId,
            context,
            handler,
            resolution.PublicationId,
            cancellationToken));

    private static Task<IResult> GetRasterItemInfo(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetInfoAsync, cancellationToken);

    private static Task<IResult> GetRasterItemKeyProperties(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetKeyPropertiesAsync, cancellationToken);

    private static Task<IResult> GetRasterItemHistograms(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetHistogramsAsync, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemMetadataAsync(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        Func<HttpContext, int, long, CancellationToken, Task<IResult>> execute,
        CancellationToken cancellationToken)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return IsSupportedJsonResponseFormat(f)
            ? await execute(context, id, rasterId, cancellationToken)
            : CreateUnsupportedJsonFormatResult(context);
    }

    private static Task<IResult> GetRasterItemInfoByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetInfoAsync, cancellationToken);

    private static Task<IResult> GetRasterItemKeyPropertiesByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetKeyPropertiesAsync, cancellationToken);

    private static Task<IResult> GetRasterItemHistogramsByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetHistogramsAsync, cancellationToken);

    private static Task<IResult> ExecuteRasterItemMetadataByServiceAsync(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        Func<HttpContext, int, long, CancellationToken, Task<IResult>> execute,
        CancellationToken cancellationToken)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteRasterItemMetadataAsync(
                resolution.LayerId, rasterId, f, context, execute, cancellationToken));

    private static Task<IResult> GetRasterItemImageSupportData(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetImageSupportDataAsync, cancellationToken);

    private static Task<IResult> GetRasterItemImageSupportDataByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetImageSupportDataAsync, cancellationToken);

    private static Task<IResult> GetRasterItemRasterFile(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetRasterFileAsync, cancellationToken);

    private static Task<IResult> GetRasterItemRasterFileByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetRasterFileAsync, cancellationToken);

    private static async Task<IResult> GetRasterItemThumbnail(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteRasterItemThumbnailAsync(
            id, rasterId, context, handler, publicationId: null, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemThumbnailAsync(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        if (publicationId is null)
        {
            var resolution = await ResolveImageLayerAsync(
                id,
                context,
                cancellationToken,
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export);
            if (resolution.ErrorResult is not null)
            {
                return resolution.ErrorResult;
            }

            id = resolution.LayerId;
            publicationId = resolution.PublicationId;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.ExportImageAsync(
            context,
            id,
            CreateRasterItemThumbnailRequest(values, rasterId),
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static Task<IResult> GetRasterItemThumbnailByService(
        string serviceId,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteRasterItemThumbnailAsync(
            resolution.LayerId,
            rasterId,
            context,
            handler,
            resolution.PublicationId,
            cancellationToken));

    private static async Task<IResult> GetKml(
        int id,
        HttpContext context,
        ImageServerKmlHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetKmlAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetKmlByService(
        string serviceId,
        HttpContext context,
        ImageServerKmlHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetKml(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> FindGet(
        int id,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.FindAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> FindGetByService(
        string serviceId,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => FindGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> FindPost(
        int id,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.FindAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> FindPostByService(
        string serviceId,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => FindPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> MeasureGet(
        int id,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.MeasureAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> MeasureGetByService(
        string serviceId,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => MeasureGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> MeasurePost(
        int id,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.MeasureAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> MeasurePostByService(
        string serviceId,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => MeasurePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeStatisticsHistogramsGet(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeStatisticsHistogramsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, new StatisticsRequest { LayerId = id, Values = values, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeStatisticsHistogramsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeStatisticsHistogramsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeStatisticsHistogramsPost(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeStatisticsHistogramsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, new StatisticsRequest { LayerId = id, Values = merged, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeStatisticsHistogramsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeStatisticsHistogramsPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeHistogramsGet(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeStatisticsHistogramsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = id, Values = values, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeHistogramsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeHistogramsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeHistogramsPost(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeStatisticsHistogramsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = id, Values = merged, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeHistogramsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeHistogramsPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetSamplesGet(
        int id,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateGetSamplesRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.GetSamplesAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> GetSamplesGetByService(
        string serviceId,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSamplesGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetSamplesPost(
        int id,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateGetSamplesRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.GetSamplesAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> GetSamplesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSamplesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeCacheInfoGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputeCacheInfoAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeCacheInfoGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeCacheInfoGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeCacheInfoPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputeCacheInfoAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeCacheInfoPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeCacheInfoPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputePixelLocationGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputePixelLocationAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputePixelLocationGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputePixelLocationGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputePixelLocationPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputePixelLocationAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputePixelLocationPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputePixelLocationPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryBoundaryGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.QueryBoundaryAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> QueryBoundaryGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryBoundaryGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryBoundaryPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.QueryBoundaryAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> QueryBoundaryPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryBoundaryPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ProjectGet(
        int id,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ProjectAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ProjectGetByService(
        string serviceId,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ProjectGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ProjectPost(
        int id,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ProjectAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ProjectPostByService(
        string serviceId,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ProjectPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeTiePointsGet(
        int id,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputeTiePointsAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeTiePointsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeTiePointsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeTiePointsPost(
        int id,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ComputeTiePointsAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeTiePointsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeTiePointsPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> CalculateVolumeGet(
        int id,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.CalculateVolumeAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> CalculateVolumeGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => CalculateVolumeGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> CalculateVolumePost(
        int id,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.CalculateVolumeAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> CalculateVolumePostByService(
        string serviceId,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => CalculateVolumePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> EstimateExportTilesSizeGet(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.EstimateAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> EstimateExportTilesSizeGetByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => EstimateExportTilesSizeGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> EstimateExportTilesSizePost(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.EstimateAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> EstimateExportTilesSizePostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => EstimateExportTilesSizePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> ExportTilesGet(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesGetAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> ExecuteExportTilesGetAsync(
        int storageLayerId,
        string publicationId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken)
    {
        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ExportTilesAsync(
            context,
            storageLayerId,
            values,
            publicationId,
            cancellationToken);
    }

    private static Task<IResult> ExportTilesGetByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesGetAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static Task<IResult> ExportTilesPost(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesPostAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> ExecuteExportTilesPostAsync(
        int storageLayerId,
        string publicationId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ExportTilesAsync(
            context,
            storageLayerId,
            merged,
            publicationId,
            cancellationToken);
    }

    private static Task<IResult> ExportTilesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesPostAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static Task<IResult> ExportTilesJobStatus(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobStatusAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobStatusByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobStatusAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobCancel(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.CancelJobAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobCancelByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.CancelJobAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobResult(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobResultAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobResultByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobResultAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static async Task<IResult> KeyPropertiesGet(
        int id,
        string? f,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetKeyPropertiesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> KeyPropertiesGetByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => KeyPropertiesGet(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> KeyPropertiesPost(
        int id,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetKeyPropertiesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> KeyPropertiesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => KeyPropertiesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetLegend(
        int id,
        string? f,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f) && !string.Equals(f, "png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetLegendAsync(context, id, cancellationToken, asPng: string.Equals(f, "png", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IResult> GetLegendByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetLegend(resolution.LayerId, f, context, handler, cancellationToken));

    // POST mirror of /legend. The GSR API for Python ImageryLayer.legend() and the JS API
    // POST to /legend; without this route the SDK receives a 405. Merge form/body over
    // the query like the other dual-method ImageServer operations so f and renderingRule can
    // arrive via either transport, then defer to the same legend handler as GET.
    private static async Task<IResult> GetLegendPost(
        int id,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        var format = ImageServerRequestValues.GetString(merged, "f");
        if (!IsSupportedJsonResponseFormat(format) && !string.Equals(format, "png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetLegendAsync(context, id, cancellationToken, ImageServerRequestValues.GetString(merged, "renderingRule"),
            asPng: string.Equals(format, "png", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IResult> GetLegendPostByService(
        string serviceId,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetLegendPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetColormap(
        int id,
        string? f,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var renderingRule = context.Request.Query["renderingRule"].ToString();
        return await handler.GetColormapAsync(context, id, renderingRule, cancellationToken);
    }

    private static Task<IResult> GetColormapByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetColormap(resolution.LayerId, f, context, handler, cancellationToken));

    // POST mirror of /colormap. Merges form/body over the query like the other dual-method
    // ImageServer operations so f and renderingRule can arrive via either transport.
    private static async Task<IResult> GetColormapPost(
        int id,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetColormapAsync(context, id, ImageServerRequestValues.GetString(merged, "renderingRule"), cancellationToken);
    }

    private static Task<IResult> GetColormapPostByService(
        string serviceId,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetColormapPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeClassStatisticsGet(
        int id,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeClassStatisticsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeClassStatisticsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeClassStatisticsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeClassStatisticsPost(
        int id,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeClassStatisticsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeClassStatisticsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeClassStatisticsPost(resolution.LayerId, context, handler, cancellationToken));

    private sealed class ImageTileCall
    {
        public required ImageServerLayerResolution Resolution { get; init; }
        public required int Level { get; init; }
        public required int Row { get; init; }
        public required int Col { get; init; }
        public required HttpContext Context { get; init; }
        public required ImageServerTileHandler Handler { get; init; }
        public required string Format { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private static Task<IResult> GetImageTile(
        int id,
        int level,
        int row,
        int col,
        HttpContext context,
        ImageServerTileHandler handler,
        string format = "png",
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteImageTileAsync(new()
            {
                Resolution = resolution,
                Level = level,
                Row = row,
                Col = col,
                Context = context,
                Handler = handler,
                Format = format,
                CancellationToken = cancellationToken
            }));

    private static Task<IResult> ExecuteImageTileAsync(ImageTileCall call)
        => ImageServerTileHandler.RefuseLevelOutsideTileInfo(call.Context, call.Level) is { } error
            ? Task.FromResult(error)
            : call.Handler.GetImageTileAsync(
                call.Context,
                call.Resolution.LayerId,
                call.Level,
                call.Row,
                call.Col,
                call.Format,
                call.Resolution.PublicationId,
                call.Resolution.PublicationLayerIndex,
                call.CancellationToken);

    private static Task<IResult> GetImageTileByService(
        string serviceId,
        int level,
        int row,
        int col,
        HttpContext context,
        ImageServerTileHandler handler,
        string format = "png",
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteImageTileAsync(new()
            {
                Resolution = resolution,
                Level = level,
                Row = row,
                Col = col,
                Context = context,
                Handler = handler,
                Format = format,
                CancellationToken = cancellationToken
            }));

    private static async Task<IResult> GetWmts(
        int id,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveImageLayerAsync(id, context, cancellationToken);
        if (resolution.ErrorResult is not null)
        {
            return resolution.ErrorResult;
        }

        return await handler.HandleAsync(
            context,
            resolution.LayerId,
            id.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken,
            publicationId: resolution.PublicationId,
            cacheLayerId: resolution.PublicationLayerIndex);
    }

    private static async Task<IResult> GetWmtsRestful(
        int id,
        string restPath,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveImageLayerAsync(id, context, cancellationToken);
        if (resolution.ErrorResult is not null)
        {
            return resolution.ErrorResult;
        }

        return await handler.HandleAsync(
            context,
            resolution.LayerId,
            id.ToString(CultureInfo.InvariantCulture),
            restPath,
            resolution.PublicationId,
            resolution.PublicationLayerIndex,
            cancellationToken);
    }

    private static Task<IResult> GetWmtsByService(
        string serviceId,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => handler.HandleAsync(
                context,
                resolution.LayerId,
                serviceId,
                cancellationToken: cancellationToken,
                publicationId: resolution.PublicationId,
                cacheLayerId: resolution.PublicationLayerIndex));

    private static Task<IResult> GetWmtsRestfulByService(
        string serviceId,
        string restPath,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => handler.HandleAsync(
                context,
                resolution.LayerId,
                serviceId,
                restPath,
                resolution.PublicationId,
                resolution.PublicationLayerIndex,
                cancellationToken));

    // Read-only raster metadata child resources. Each GET validates the f format and the
    // layer, then delegates to the shared handler; each POST mirror reads the body solely to
    // honour the f parameter (GSR SDK clients hydrate these resources via POST {"f":"json"}).
    private static Task<IResult> GetStatisticsResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetStatisticsAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetStatisticsResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetStatisticsResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetStatisticsResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetStatisticsResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetStatisticsResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetStatisticsResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetHistogramsResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetHistogramsAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetHistogramsResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetHistogramsResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetHistogramsResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetHistogramsResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetHistogramsResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetHistogramsResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetRasterAttributeTableResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetRasterAttributeTableAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetRasterAttributeTableResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterAttributeTableResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterAttributeTableResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetRasterAttributeTableResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetRasterAttributeTableResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterAttributeTableResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetRasterFunctionInfosResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetRasterFunctionInfosAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetRasterFunctionInfosResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterFunctionInfosResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterFunctionInfosResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetRasterFunctionInfosResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetRasterFunctionInfosResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterFunctionInfosResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExecuteRasterMetadataAsync(
        int id,
        string? f,
        HttpContext context,
        Func<int, CancellationToken, Task<IResult>> handler,
        CancellationToken cancellationToken)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler(id, cancellationToken);
    }

    private static async Task<(string? Format, IResult? Error)> ReadPostFormatAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return (null, bodyValues.Error);
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return (ImageServerRequestValues.GetString(merged, "f"), null);
    }

    private static Task<IResult> ResolveLayerAndRunAsync(
        LayerCall call,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
        => ResolveAndRunAsync(
            () => ResolveImageLayerAsync(call.LayerId, call.Context, call.CancellationToken, call.Operation),
            execute);

    private static Task<IResult> ResolveServiceAndRunAsync(
        ServiceCall call,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
        => ResolveAndRunAsync(
            () => ResolveImageServiceLayerAsync(call.ServiceId, call.Context, call.CancellationToken, call.Operation),
            execute);

    private static async Task<IResult> ResolveAndRunAsync(
        Func<Task<ImageServerLayerResolution>> resolve,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
    {
        var resolution = await resolve().ConfigureAwait(false);
        return resolution.ErrorResult ?? await execute(resolution);
    }

    private static async Task<ImageServerLayerResolution> ResolveImageServiceLayerAsync(
        string serviceId,
        HttpContext context,
        CancellationToken cancellationToken,
        AuthorizationOperation authorizationOperation = AuthorizationOperation.Query)
    {
        var resolver = context.RequestServices.GetRequiredService<IImageServerLayerResolver>();
        var resolution = await resolver.ResolveFirstAccessibleLayerAsync(
            serviceId,
            context,
            authorizationOperation,
            cancellationToken).ConfigureAwait(false);
        ImageServerV2Lookups.RecordRouteBinding(context, resolution, authorizationOperation);
        RecordImageServerLayerUsage(context, resolution);
        return resolution;
    }

    private static async Task<IResult?> ValidateImageLayerAsync(
        int layerId,
        HttpContext context,
        CancellationToken cancellationToken,
        Honua.Core.Features.Authorization.Domain.AuthorizationOperation authorizationOperation =
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Query)
        => (await ResolveImageLayerAsync(
            layerId,
            context,
            cancellationToken,
            authorizationOperation).ConfigureAwait(false))
            .ErrorResult;

    private static async Task<ImageServerLayerResolution> ResolveImageLayerAsync(
        int layerId,
        HttpContext context,
        CancellationToken cancellationToken,
        Honua.Core.Features.Authorization.Domain.AuthorizationOperation authorizationOperation =
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Query)
    {
        // A service-scoped route has already resolved and authorized its own publication for
        // this storage layer; re-validating by storage id alone could bind (and authorize) a
        // different publication that shares the layer.
        if (ImageServerV2Lookups.TryGetRouteBinding(context, layerId, authorizationOperation, out var routeResolution))
        {
            RecordImageServerLayerUsage(context, routeResolution);
            return routeResolution;
        }

        var resolver = context.RequestServices.GetRequiredService<IImageServerLayerResolver>();
        var resolution = await resolver.ValidateLayerAsync(
            layerId,
            context,
            authorizationOperation,
            cancellationToken).ConfigureAwait(false);
        ImageServerV2Lookups.RecordRouteBinding(context, resolution, authorizationOperation);
        RecordImageServerLayerUsage(context, resolution);
        return resolution;
    }

    private static void RecordImageServerLayerUsage(HttpContext context, ImageServerLayerResolution resolution)
    {
        if (resolution.ErrorResult is not null)
        {
            return;
        }

        var layerId = resolution.PublicationLayerIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? resolution.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = context.Request.Path.Value ?? string.Empty;
        var lastSlash = path.LastIndexOf('/');
        var operation = lastSlash >= 0 && lastSlash + 1 < path.Length ? path[(lastSlash + 1)..] : context.Request.Method;
        Honua.Infrastructure.Observability.LayerUsageContext.Record(
            context,
            new Honua.Infrastructure.Observability.LayerUsageObservation("geoservices", operation, [layerId])
            {
                Service = resolution.ServiceId,
                Bbox = context.Request.Query.TryGetValue("bbox", out var bbox) && !string.IsNullOrWhiteSpace(bbox.ToString())
                    ? bbox.ToString().Trim()
                    : null
            });
    }

    private static bool IsSupportedJsonResponseFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedExportResponseFormat(string? format)
        => IsSupportedJsonResponseFormat(format) ||
           string.Equals(format, InlineImageFormat, StringComparison.OrdinalIgnoreCase);

    private static async Task<(IReadOnlyDictionary<string, StringValues>? Values, IResult? Error)> ReadPostValuesAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is not null)
        {
            return (bodyValues, null);
        }

        if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
        {
            return (null, GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType));
        }

        return (null, StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body."));
    }

    private static Dictionary<string, StringValues> MergeQueryAndBodyValues(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> bodyValues)
    {
        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    private static ExportImageRequest CreateExportImageRequest(IReadOnlyDictionary<string, StringValues> values)
        => new()
        {
            Bbox = ImageServerRequestValues.GetString(values, "bbox"),
            Size = ImageServerRequestValues.GetString(values, "size"),
            ImageSr = ImageServerRequestValues.GetString(values, "imageSR") ?? ImageServerRequestValues.GetString(values, "imageSr"),
            BboxSr = ImageServerRequestValues.GetString(values, "bboxSR") ?? ImageServerRequestValues.GetString(values, "bboxSr"),
            Format = ImageServerRequestValues.GetString(values, "format") ?? "png",
            PixelType = ImageServerRequestValues.GetString(values, "pixelType"),
            NoData = ImageServerRequestValues.GetString(values, "noData"),
            NoDataInterpretation = ImageServerRequestValues.GetString(values, "noDataInterpretation") ?? "esriNoDataMatchAny",
            Interpolation = ImageServerRequestValues.GetString(values, "interpolation"),
            Compression = ImageServerRequestValues.GetString(values, "compression"),
            CompressionQuality = TryGetInt(values, "compressionQuality"),
            BandIds = ImageServerRequestValues.GetString(values, "bandIds"),
            MosaicRule = ImageServerRequestValues.GetString(values, "mosaicRule"),
            RenderingRule = ImageServerRequestValues.GetString(values, "renderingRule"),
            MultidimensionalDefinition = ImageServerRequestValues.GetString(values, "multidimensionalDefinition"),
            Time = ImageServerRequestValues.GetString(values, "time"),
            F = ImageServerRequestValues.GetString(values, "f") ?? "json"
        };

    private static ExportImageRequest CreateRasterItemImageRequest(
        IReadOnlyDictionary<string, StringValues> values,
        long rasterId)
        => LockToRaster(CreateExportImageRequest(values), rasterId);

    // Thumbnail is a small rendered preview of one raster item. It reuses the shared export
    // pipeline (no new data pathway): the item is locked via mosaicRule and a small default size
    // is applied when the client does not request one. Unlike the item image resource, thumbnail
    // defaults to returning image bytes (f=image) so the resource behaves like the GSR thumbnail
    // preview, while still honouring an explicit f=json/pjson for an href envelope.
    private const string DefaultThumbnailSize = "200,200";

    private static ExportImageRequest CreateRasterItemThumbnailRequest(
        IReadOnlyDictionary<string, StringValues> values,
        long rasterId)
    {
        var item = LockToRaster(CreateExportImageRequest(values), rasterId);
        return item with { Size = item.Size ?? DefaultThumbnailSize, F = ImageServerRequestValues.GetString(values, "f") ?? InlineImageFormat };
    }

    // A raster item renders one locked raster, so the time and multidimensional slices that choose
    // between rasters are not forwarded.
    private static ExportImageRequest LockToRaster(ExportImageRequest request, long rasterId)
        => request with
        {
            MosaicRule = FormattableString.Invariant($"{{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[{rasterId}]}}"),
            MultidimensionalDefinition = null,
            Time = null,
        };

    internal static IdentifyRequest CreateIdentifyRequest(IReadOnlyDictionary<string, StringValues> values)
        => new()
        {
            Geometry = ImageServerRequestValues.GetString(values, "geometry") ?? string.Empty,
            GeometryType = ImageServerRequestValues.GetString(values, "geometryType") ?? "esriGeometryPoint",
            Sr = ImageServerRequestValues.GetString(values, "sr"),
            MosaicRule = ImageServerRequestValues.GetString(values, "mosaicRule"),
            RenderingRule = ImageServerRequestValues.GetString(values, "renderingRule"),
            MultidimensionalDefinition = ImageServerRequestValues.GetString(values, "multidimensionalDefinition"),
            PixelSize = TryParsePixelSize(values, "pixelSize"),
            Time = ImageServerRequestValues.GetString(values, "time"),
            ReturnGeometry = TryGetBool(values, "returnGeometry") ?? true,
            ReturnCatalogItems = TryGetBool(values, "returnCatalogItems") ?? false,
            F = ImageServerRequestValues.GetString(values, "f") ?? "json"
        };

    private static int? TryGetInt(IReadOnlyDictionary<string, StringValues> values, string key)
        => int.TryParse(ImageServerRequestValues.GetString(values, key), CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static int? TryParsePixelSize(IReadOnlyDictionary<string, StringValues> values, string key)
    {
        var raw = ImageServerRequestValues.GetString(values, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
        {
            return intValue;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) &&
            double.IsFinite(doubleValue))
        {
            return TryRoundPositivePixelSize(Math.Abs(doubleValue));
        }

        if (trimmed.Contains(','))
        {
            var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var px) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var py) &&
                double.IsFinite(px) &&
                double.IsFinite(py))
            {
                return TryRoundPositivePixelSize((Math.Abs(px) + Math.Abs(py)) / 2.0);
            }
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var hasX = TryReadJsonDouble(doc.RootElement, "x", out var px);
                    var hasY = TryReadJsonDouble(doc.RootElement, "y", out var py);
                    if (hasX && hasY)
                    {
                        return TryRoundPositivePixelSize((Math.Abs(px) + Math.Abs(py)) / 2.0);
                    }

                    if (hasX)
                    {
                        return TryRoundPositivePixelSize(Math.Abs(px));
                    }
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;

        static int? TryRoundPositivePixelSize(double magnitude)
        {
            if (magnitude <= 0d || magnitude > int.MaxValue)
            {
                return null;
            }

            var rounded = Math.Round(magnitude, MidpointRounding.AwayFromZero);
            return rounded is >= 1d and <= int.MaxValue ? (int)rounded : 1;
        }
    }

    private static bool TryReadJsonDouble(JsonElement obj, string propertyName, out double value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out value) && double.IsFinite(value))
                {
                    return true;
                }

                if (prop.Value.ValueKind == JsonValueKind.String &&
                    double.TryParse(prop.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    double.IsFinite(value))
                {
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static bool? TryGetBool(IReadOnlyDictionary<string, StringValues> values, string key)
        => bool.TryParse(ImageServerRequestValues.GetString(values, key), out var value) ? value : null;

    // geometry is optional here: a COG-only layer answers without one, and the handler refuses a
    // catalog layer whose request has none. A supplied geometry must be complete and valid.
    private static bool TryValidateComputeStatisticsHistogramsRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "geometry")))
        {
            return true;
        }

        var geometryType = ImageServerRequestValues.GetString(values, "geometryType");
        if (string.IsNullOrWhiteSpace(geometryType))
        {
            error = "geometryType is required.";
            return false;
        }

        if (!TryValidateEsriGeometry(ImageServerRequestValues.GetString(values, "geometry"), geometryType, out error))
        {
            return false;
        }

        return true;
    }

    private static bool TryValidateGetSamplesRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "geometry")))
        {
            error = "geometry is required.";
            return false;
        }

        return true;
    }

    private static bool TryValidateComputeClassStatisticsRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        var classDescriptions = ImageServerRequestValues.GetString(values, "classDescriptions");
        if (string.IsNullOrWhiteSpace(classDescriptions))
        {
            error = "classDescriptions is required.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(classDescriptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("classes", out var classesElement) ||
                classesElement.ValueKind != JsonValueKind.Array)
            {
                error = "classDescriptions must be a JSON object containing a classes array.";
                return false;
            }
        }
        catch (JsonException)
        {
            error = "classDescriptions must be valid JSON.";
            return false;
        }

        return true;
    }

    private static bool TryValidateEsriGeometry(
        string? geometry,
        string geometryType,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(geometry))
        {
            error = "geometry is required.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(geometry);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "geometry must be a JSON object.";
                return false;
            }

            if (string.Equals(geometryType, "esriGeometryEnvelope", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasNumericProperty(document.RootElement, "xmin") ||
                    !HasNumericProperty(document.RootElement, "ymin") ||
                    !HasNumericProperty(document.RootElement, "xmax") ||
                    !HasNumericProperty(document.RootElement, "ymax"))
                {
                    error = "geometry must be an envelope JSON object with xmin, ymin, xmax, and ymax.";
                    return false;
                }

                return true;
            }

            if (string.Equals(geometryType, "esriGeometryPolygon", StringComparison.OrdinalIgnoreCase))
            {
                if (!document.RootElement.TryGetProperty("rings", out var ringsElement) ||
                    ringsElement.ValueKind != JsonValueKind.Array)
                {
                    error = "geometry must be a polygon JSON object with rings.";
                    return false;
                }

                return true;
            }

            error = "geometryType must be esriGeometryEnvelope or esriGeometryPolygon.";
            return false;
        }
        catch (JsonException)
        {
            error = "geometry must be valid JSON.";
            return false;
        }
    }

    private static bool HasNumericProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number;

    private static IResult CreateUnsupportedJsonFormatResult(HttpContext context)
        => StandardErrorHelpers.CreateBadRequest(context, "Only JSON format is supported. Use f=json or f=pjson");

    private static IResult CreateUnsupportedExportFormatResult(HttpContext context)
        => StandardErrorHelpers.CreateBadRequest(context, "Only JSON and image formats are supported. Use f=json, f=pjson, or f=image");
}
