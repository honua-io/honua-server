// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Configuration;
using Honua.Server.Features.Admin.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin;

public static class AdminServiceCollectionExtensions
{
    public static IServiceCollection AddEnhancedAdminServices(this IServiceCollection services)
    {
        services.TryAddSingleton<IConfigurationValidator, ConfigurationValidator>();
        services.TryAddSingleton<IConfigurationDiscovery>(sp => (ConfigurationValidator)sp.GetRequiredService<IConfigurationValidator>());
        services.TryAddSingleton<IExternalServiceDiscoveryNetworkGuard, ExternalServiceDiscoveryNetworkGuard>();
        services.TryAddScoped<ExternalServiceDiscoveryService>();
        services.AddHttpClient(ExternalServiceDiscoveryService.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HonuaServer/1.0");
            client.Timeout = TimeSpan.FromMinutes(2);
            // Bounds buffered (ResponseContentRead) requests such as token POSTs; the streaming JSON
            // discovery path applies the same bound explicitly.
            client.MaxResponseContentBufferSize = ExternalServiceDiscoveryService.MaxJsonResponseBytes;
        })
        // SSRF hardening: never follow redirects and pin connections to guard-validated resolved
        // addresses (DNS-rebinding defense).
        .ConfigurePrimaryHttpMessageHandler(static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            ExternalServiceDiscoveryService.PinnedDnsOptions));

        services.AddBasemapTileProxyClient();

        // Register configuration documentation service (existing)
        services.TryAddScoped<ConfigurationDocumentationService>();

        // Register enhanced configuration discovery service
        services.TryAddScoped<ConfigurationDiscoveryService>();

        services.AddLayerValidation();
        services.TryAddScoped<Honua.Core.Features.Admin.Abstractions.IImportedDataConnection, ImportedDataConnection>();

        // Secure-connection governance: host allowlist enforcement + connection
        // audit trail. Scoped because it consumes the scoped IAuditLog sink.
        services.TryAddScoped<SecureConnectionGovernance>();

        // Disconnected-sync conflict resolution. Scoped because it consumes the scoped
        // conflict repository, audit sink, and the protocol adapter's shared-edit-pipeline applier.
        services.TryAddScoped<ReplicaConflictResolutionService>();

        return services;
    }

    private static void AddLayerValidation(this IServiceCollection services)
    {
        services.TryAddScoped(sp => new LayerValidationDependencies(
            sp.GetRequiredService<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>(),
            sp.GetRequiredService<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>(),
            sp.GetService<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>())
        {
            Logger = sp.GetService<ILogger<LayerValidationService>>(),
        });
        services.TryAddScoped<LayerValidationService>();
    }

    private static void AddBasemapTileProxyClient(this IServiceCollection services)
        => services.AddHttpClient(BasemapTileProxyEndpoints.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = BasemapTileProxyEndpoints.MaxTileBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                BasemapTileProxyEndpoints.PinnedDnsOptions));
}
