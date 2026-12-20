// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.ZarrParser;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Zarr;

internal static class ZarrServiceCollectionExtensions
{
    public static IServiceCollection AddZarrServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<ZarrMetadataExtractor>();
        services.AddSingleton<ZarrSubsetReader>();
        services.TryAddSingleton<IZarrStore>(provider =>
        {
            var logger = provider.GetService<ILoggerFactory>()?.CreateLogger<InMemoryZarrStore>();
            if (logger is not null)
            {
                ZarrLog.ZarrStoreSelected(logger, nameof(InMemoryZarrStore));
            }

            return new InMemoryZarrStore();
        });
        // Tile authorization and publication lookup use the current request scope.
        services.AddScoped<IZarrTileService, ZarrTileService>();
        services.AddSingleton<IZarrPointSliceReader, ZarrPointSliceReader>();
        services.AddSingleton<IZarrRasterSliceReader, ZarrRasterSliceReader>();
        return services;
    }
}
