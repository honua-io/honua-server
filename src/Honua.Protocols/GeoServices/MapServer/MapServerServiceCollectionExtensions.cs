// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Configuration;

namespace Honua.Protocols.GeoServices.MapServer;

internal static class MapServerServiceCollectionExtensions
{
    public static IServiceCollection AddMapServer(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // MapServer uses core services (IFeatureReader, ILayerStyleCatalog) which are already registered.
        // Rendering is handled by static utility classes (SkiaMapRenderer, StyleTranslator, etc.).
        // Query endpoints reuse FeatureServer query handling for GeoServices REST parity.
        services.AddSingleton<Honua.Infrastructure.Rendering.RasterRenderCapacityLimiter>();
        services.AddExportTilesArtifactBudget(configuration);

        // Opt-in dynamicLayers workspace (source.type=dataLayer) allowlist. Defaults OFF; the
        // mapLayer dynamic-layer path stays available regardless. Workspace data layers resolve
        // to published resources backed by the allowlisted workspace and never accept ad-hoc SQL
        // or unpublished tables.
        services.Configure<MapServerDynamicLayersOptions>(
            configuration.GetSection(MapServerDynamicLayersOptions.SectionName));

        // Durable tile-export map source: the singleton producer/fence resolve scoped services per
        // job via IServiceScopeFactory, so the singleton TileExport executor can render MapServer
        // tiles from a pinned plan HTTP-independently.
        services.AddSingleton<Honua.Infrastructure.Tiles.ITileExportPackageProducer, Tiles.MapTileExportProducer>();
        services.AddSingleton<Honua.Infrastructure.Tiles.ITileExportSourceFence, Tiles.MapTileExportSourceFence>();

        return services;
    }
}
