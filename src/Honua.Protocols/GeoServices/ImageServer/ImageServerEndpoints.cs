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

internal static partial class ImageServerEndpoints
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
            .WithMetadata(GeoServicesIdentifyGeometryMetadata.Instance)
            .WithRouteMeta(scope, new() { Name = "Identify", DisplayName = "Identify Pixel Values", Summary = "Get pixel values at a point", Description = "Returns pixel values and metadata for all bands at the specified geographic location", ServiceDescription = "" }).Produces<IdentifyResponse>().Produces(400).Produces(404);
        (scope == ImageServerRouteScope.ServiceId ? group.MapPost("/identify", IdentifyPostByService) : group.MapPost("/identify", IdentifyPost))
            .WithMetadata(GeoServicesIdentifyGeometryMetadata.Instance)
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
