// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Features.Admin.LayerUsage;

internal static class LayerUsageServiceCollectionExtensions
{
    public static IServiceCollection AddHonuaLayerUsage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<LayerUsageOptions>()
            .Bind(configuration.GetSection(LayerUsageOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ILayerUsageStore, InMemoryLayerUsageStore>();
        return services;
    }

    public static IApplicationBuilder UseHonuaLayerUsageSampling(this IApplicationBuilder app)
        => app.UseMiddleware<LayerUsageSamplingMiddleware>();
}
