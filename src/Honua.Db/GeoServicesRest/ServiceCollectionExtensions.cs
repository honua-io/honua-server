// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.GeoServicesRest.Features.FeatureStore;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Db.GeoServicesRest;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddGeoServicesRestFeatureProvider(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Typed-HttpClient registration: lets host applications attach resilience
        // / retry / telemetry handlers via the same well-known name without
        // taking a hard dependency on this provider's internals.
        //
        // The primary handler MUST be the SSRF-hardened pinned-DNS handler:
        // it disables automatic redirects (so a remote 3xx cannot bounce a
        // validated public request to an internal address) and re-validates the
        // resolved IP at connect time against private/loopback/link-local/CGNAT/
        // ULA/reserved ranges (incl. 169.254.169.254 cloud metadata). Without
        // this, the federated client would follow redirects and apply no IP
        // filtering at runtime — a full SSRF + DNS-rebinding exposure.
        //
        // A per-request timeout and the shared retry/circuit-breaker policy (reused from
        // Honua.Core.Features.Infrastructure.Resilience rather than a bespoke policy here)
        // guard against a slow/unresponsive federated GSR endpoint hanging a request or
        // hammering a downed one.
        services
            .AddHttpClient<IGeoServicesRestFeatureClient, GeoServicesRestFeatureClient>(GeoServicesRestServiceClientName.Default)
            .ConfigurePrimaryHttpMessageHandler(
                static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(GeoServicesRestOutboundGuard.PinnedDnsOptions))
            .ConfigureHttpClient(static client => client.Timeout = GeoServicesRestFeatureClient.DefaultRequestTimeout)
            .AddHttpResiliencePolicy("arcgis-rest");

        services.AddScoped<GeoServicesRestFeatureStore>(sp => new GeoServicesRestFeatureStore(
            sp.GetRequiredService<IGeoServicesRestFeatureClient>(),
            sp.GetRequiredService<ILogger<GeoServicesRestFeatureStore>>(),
            Honua.Core.Features.FeatureStore.Services.LayerReadSecurityResolver.FromServices(sp)));
        services.AddScoped<IFeatureDataProvider>(sp => sp.GetRequiredService<GeoServicesRestFeatureStore>());

        return services;
    }
}
