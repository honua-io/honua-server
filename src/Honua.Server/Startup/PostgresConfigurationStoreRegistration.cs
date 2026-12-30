// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.RateLimiting;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Features.Infrastructure.SecurityState;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Startup;

internal static class PostgresConfigurationStoreRegistration
{
    public static IServiceCollection AddPostgresConfigurationStores(this IServiceCollection services)
    {
        services.TryAddSingleton<ManagedDataProtection>();
        services.TryAddSingleton<PostgresConfigurationDocuments>();
        services.AddOptions<ConfigurationGenerationOptions>()
            .BindConfiguration(ConfigurationGenerationOptions.SectionName);
        services.AddHttpContextAccessor();
        services.TryAddScoped<RequestConfigurationGeneration>();
        services.TryAddScoped<IConfigurationGenerationSource>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<RequestConfigurationGeneration>() : null!);
        services.TryAddSingleton<PostgresOidcProviderStore>();
        services.TryAddSingleton<PostgresRateLimitPolicyStore>();
        services.TryAddSingleton<PostgresRateLimitCounterStore>(provider => HasDatabase(provider)
            ? new PostgresRateLimitCounterStore(provider.GetRequiredService<JobStoreDatabase>()) : null!);
        services.TryAddSingleton<PostgresAgentAuthorityStore>();
        services.TryAddSingleton<IAgentAuthorityStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresAgentAuthorityStore>() : null!);
        services.TryAddSingleton<PostgresClientCertificateTrustStore>();
        services.TryAddSingleton<OidcRuntimeProviderRegistry>();
        services.TryAddSingleton<ConfigurationRuntimeRefresh>(CreateConfigurationRuntimeRefresh);
        services.TryAddSingleton<IConfigurationGenerationRefresher>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<ConfigurationRuntimeRefresh>() : null!);
        services.AddHostedService<ConfigurationGenerationPollingService>();
        services.RemoveAll<IOidcProviderStore>();
        services.AddSingleton<IOidcProviderStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresOidcProviderStore>()
            : new InMemoryOidcProviderStore(provider.GetService<IHttpClientFactory>(), provider.GetRequiredService<OidcRuntimeProviderRegistry>()));
        services.RemoveAll<IRateLimitPolicyStore>();
        services.AddSingleton<IRateLimitPolicyStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresRateLimitPolicyStore>() : new InMemoryRateLimitPolicyStore());
        AddRuntimeSettingsStores(services);
        services.RemoveAll<IClientCertificateTrustStore>();
        services.AddSingleton<IClientCertificateTrustStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresClientCertificateTrustStore>()
            : new InMemoryClientCertificateTrustStore(provider.GetRequiredService<IOptions<ClientCertificateAuthenticationOptions>>()));
        return services;
    }

    private static void AddRuntimeSettingsStores(IServiceCollection services)
    {
        services.TryAddSingleton<PostgresRuntimeCorsSettingsStore>();
        services.RemoveAll<IRuntimeCorsSettingsStore>();
        services.AddSingleton<IRuntimeCorsSettingsStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresRuntimeCorsSettingsStore>() : new InMemoryRuntimeCorsSettingsStore());
        services.TryAddSingleton<PostgresRuntimeServerSettingsStore>();
        services.RemoveAll<IRuntimeServerSettingsStore>();
        services.AddSingleton<IRuntimeServerSettingsStore>(provider => HasDatabase(provider)
            ? provider.GetRequiredService<PostgresRuntimeServerSettingsStore>() : new InMemoryRuntimeServerSettingsStore());
    }

    private static ConfigurationRuntimeRefresh CreateConfigurationRuntimeRefresh(IServiceProvider provider)
    {
        var refresh = new ConfigurationRuntimeRefresh(
            provider.GetRequiredService<PostgresConfigurationDocuments>(),
            provider.GetRequiredService<OidcRuntimeProviderRegistry>(),
            provider.GetService<IOptions<ConfigurationGenerationOptions>>());
        if (HasDatabase(provider))
        {
            var trustStore = provider.GetRequiredService<PostgresClientCertificateTrustStore>();
            var logger = provider.GetService<ILogger<ConfigurationRuntimeRefresh>>();
            refresh.RegisterClientCertificateTrustRefresh(
                trustStore.RefreshSnapshotAsync, logger, provider.GetService<TimeProvider>());
        }

        return refresh;
    }

    private static bool HasDatabase(IServiceProvider provider) => provider.GetService<NpgsqlDataSource>() is not null;
}
