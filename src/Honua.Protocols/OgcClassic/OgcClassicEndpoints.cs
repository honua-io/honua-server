// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.Protocols.Ogc.Classic.Wps20;

namespace Honua.Protocols.Ogc.Classic;

internal static class OgcClassicEndpoints
{
    public static IEndpointRouteBuilder MapOgcClassicEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapWps20Endpoint();

        // Per-service and per-layer access checks run in ResolveAccessibleWmtsLayersAsync.
        endpoints.MapGet("/rest/services/{serviceId}/MapServer/WMTS",
                static (HttpContext context, CancellationToken cancellationToken) => WmtsRequestHandlers.HandleWmts(context))
            .WithDisplayName("WMTS Service")
            .WithName("MapServerWmts")
            .WithSummary("OGC WMTS endpoint")
            .WithDescription("Provides OGC WMTS GetCapabilities, GetTile, and GetFeatureInfo operations")
            .WithTags("WMTS", "OGC", "MapServer")
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache())
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        // Per-service and per-layer access checks run in ResolveAccessibleWmtsLayersAsync.
        endpoints.MapGet("/rest/services/{serviceId}/MapServer/WMTS/{**restPath}",
                static (HttpContext context, CancellationToken cancellationToken) => WmtsRequestHandlers.HandleWmtsRestful(context))
            .WithDisplayName("WMTS RESTful Resource")
            .WithName("MapServerWmtsRestful")
            .WithSummary("OGC WMTS RESTful endpoint")
            .WithDescription("Provides OGC WMTS RESTful resources for capabilities, tiles, and feature info")
            .WithTags("WMTS", "OGC", "MapServer")
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache())
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        // Per-service and per-layer access checks run in ResolveAccessibleWmtsLayersAsync.
        endpoints.MapGet("/ogc/services/{serviceId}/wmts",
                static (HttpContext context, CancellationToken cancellationToken) => WmtsRequestHandlers.HandleWmts(context))
            .WithDisplayName("WMTS Service (OGC Alias)")
            .WithName("OgcServiceWmts")
            .WithSummary("OGC WMTS endpoint (service-scoped alias)")
            .WithDescription("Service-scoped OGC WMTS endpoint")
            .WithTags("WMTS", "OGC")
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache())
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        endpoints.MapGet("/rest/services/{serviceId}/MapServer/WMS",
                static (HttpContext context, CancellationToken cancellationToken) => WmsRequestHandlers.HandleWms(context))
            .WithDisplayName("WMS Service")
            .WithName("MapServerWms")
            .WithSummary("OGC WMS endpoint")
            .WithDescription("Provides OGC WMS GetCapabilities, GetMap, and GetFeatureInfo operations")
            .WithTags("WMS", "OGC", "MapServer")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        endpoints.MapGet("/ogc/services/{serviceId}/wms",
                static (HttpContext context, CancellationToken cancellationToken) => WmsRequestHandlers.HandleWms(context))
            .WithDisplayName("WMS Service (OGC Alias)")
            .WithName("OgcServiceWms")
            .WithSummary("OGC WMS endpoint (service-scoped alias)")
            .WithDescription("Service-scoped OGC WMS endpoint")
            .WithTags("WMS", "OGC")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        MapCatalogOgcClassicEndpoints(endpoints);

        return endpoints;
    }

    private static void MapCatalogOgcClassicEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/ogc/wms",
                static (HttpContext context, CancellationToken cancellationToken) => WmsRequestHandlers.HandleCatalogWms(context))
            .WithDisplayName("WMS Catalog Capabilities")
            .WithName("OgcCatalogWms")
            .WithSummary("Catalog-wide OGC WMS GetCapabilities endpoint")
            .WithDescription("Publishes one OGC WMS capabilities document listing every visible layer across services")
            .WithTags("WMS", "OGC")
            .CacheOutput(policy => policy.NoCache());

        // Per-layer access checks run in CollectAccessibleCatalogWmtsLayersAsync.
        endpoints.MapGet("/ogc/wmts",
                static (HttpContext context, CancellationToken cancellationToken) => WmtsRequestHandlers.HandleCatalogWmts(context))
            .WithDisplayName("WMTS Catalog Capabilities")
            .WithName("OgcCatalogWmts")
            .WithSummary("Catalog-wide OGC WMTS GetCapabilities endpoint")
            .WithDescription("Publishes one OGC WMTS capabilities document listing every visible tile layer across services")
            .WithTags("WMTS", "OGC")
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache());
    }
}
