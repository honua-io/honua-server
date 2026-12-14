// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.Query;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

internal static class Wfs20ServiceCollectionExtensions
{
    internal static IServiceCollection AddWfs20(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<Wfs20Options>(
            configuration.GetSection(Wfs20Options.SectionName));

        // Register WFS 2.0 core services following established patterns
        // The shared OGC geometry conversion service lives in Honua.Protocols.Ogc.Shared
        // and is consumed by both the OGC API Features and WFS 2.0 adapters; register it
        // here too so WFS works without the OGC API module's registrations.
        services.TryAddScoped<OgcFeaturesGeometryServices>();
        services.TryAddScoped<IQueryProcessor, QueryProcessor>();
        services.TryAddScoped<IEditProcessor, EditProcessor>();
        services.TryAddScoped<Wfs20QueryParameterAdapter>();
        services.TryAddScoped<Wfs20EditParameterAdapter>();
        services.AddScoped<Wfs20QueryServices>();
        services.AddScoped<Wfs20EditServices>();
        services.AddScoped(provider => new Lazy<Wfs20EditServices>(provider.GetRequiredService<Wfs20EditServices>));
        services.AddScoped<Wfs20SpatialServices>();
        services.AddScoped<Wfs20Handler>();
        services.TryAddSingleton<IWfsStoredQueryStore, InMemoryWfsStoredQueryStore>();

        // Register additional WFS 2.0 services for comprehensive OGC compliance
        services.AddScoped<GmlSerializer>();

        return services;
    }
}
