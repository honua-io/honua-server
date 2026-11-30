// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal static class Wcs20ServiceCollectionExtensions
{
    internal static IServiceCollection AddWcs20(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped(sp => new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
        {
            RasterStore = sp.GetRequiredService<IRasterStore>(),
            ZarrStore = sp.GetRequiredService<IZarrStore>(),
            ZarrRasterSliceReader = sp.GetRequiredService<IZarrRasterSliceReader>(),
            AdmissionPolicy = sp.GetService<IRasterAdmissionPolicy>()
        }));
        services.AddScoped<Wcs20Handler>();

        return services;
    }
}
