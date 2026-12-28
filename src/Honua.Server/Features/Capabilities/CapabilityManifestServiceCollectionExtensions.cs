// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Infrastructure.Abstractions;
using Honua.Server.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Honua.ServiceDefaults;

namespace Honua.Server.Features.Capabilities;

internal static class CapabilityManifestServiceCollectionExtensions
{
    public static IServiceCollection AddCapabilityManifest(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        // Bind the experimental feature-flag options so the manifest snapshot can carry them;
        // the manifest acts on them elsewhere.
        services.AddCapabilityFlagOptions(configuration);
        // The unified capability registry (ADR-0058) is the single source of truth
        // the shared CapabilityGateEndpointFilter resolves against. Register it here
        // so the gate filter can resolve ICapabilityRegistry from DI. The manifest can also
        // derive its composition from it when the staged switch below selects that (TryAdd-safe).
        services.AddCapabilityRegistry();
        // Staged switch selecting the registry-derived composition.
        services.Configure<CapabilityManifestFeatureOptions>(options =>
            options.FromRegistry = configuration.GetValue<bool>(
                CapabilityManifestFeatureOptions.FromRegistryConfigKey));
        services.TryAddSingleton<RealtimeCapabilityLimits>();
        services.AddSingleton(sp => CreateOptionsSnapshot(sp, configuration));
        services.AddSingleton<DeploymentCapabilityProfile>();
        services.AddSingleton<DeploymentIdentity>();
        services.AddSingleton<DeploymentCapabilityRouteCatalog>();
        // Owned by CapabilityManifestRuntimeInventory so the manifest service stays within
        // the collaborator limit. Both singletons read the shared canonical capability projection.
        services.AddSingleton<CapabilityProjectionCatalog>();
        services.AddSingleton<ManifestRoutedCapabilityIndex>();
        // Test and custom hosts can intentionally bypass the infrastructure composition root.
        // Keep the manifest resolvable there while preserving the canonical instance that
        // infrastructure startup registered and used to make provider-registration decisions.
        services.TryAddSingleton(_ => new WarehouseProviderDecisions(configuration));
        services.AddScoped<CapabilityManifestOptionalServices>();
        services.AddScoped<CapabilityManifestRuntimeInventory>();
        services.AddScoped<ICapabilityManifestService, CapabilityManifestService>();
        return services;
    }

    private static CapabilityManifestOptionsSnapshot CreateOptionsSnapshot(IServiceProvider services, IConfiguration configuration)
    {
        var snapshot = ActivatorUtilities.CreateInstance<CapabilityManifestOptionsSnapshot>(services);
        snapshot.ApplyRuntimeProtocols(
            configuration,
            services.GetService<Microsoft.Extensions.Options.IOptions<Honua.Ai.Protocols.Mcp.McpOptions>>()?.Value);
        snapshot.ApplyImportLimits(services.GetService<Honua.Core.Features.Import.Domain.ImportLimits>());
        snapshot.ApplyEffectiveLimits(services.GetService<EffectiveLimits>());
        return snapshot;
    }
}
