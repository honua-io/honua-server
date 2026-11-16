// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Infrastructure.Monitoring;

internal static class OpsSelfCheckRegistration
{
    public static void AddOpsSelfChecks(this IServiceCollection services)
    {
        services.AddHttpClient(OpsSelfCheckSource.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(PublicHealthCheckHttpHandler.Create);
        services.AddSingleton(sp => new OpsSelfCheckEnvironment(
            sp.GetService<OpsKeyRingCertificateLifetime>()?.ExpiresAt,
            OpsSelfCheckEnvironment.ReadVersion()));
        services.AddSingleton<IOpsSelfCheckSource>(sp => new OpsSelfCheckSource(
            sp.GetRequiredService<IHttpClientFactory>(),
            cancellationToken => ReadProvidersAsync(sp, cancellationToken),
            sp.GetRequiredService<OpsSelfCheckEnvironment>()));
        services.AddSingleton<OpsSelfChecks>();
        services.AddHostedService<OpsSelfCheckSampler>();
    }

    private static async Task<IReadOnlyList<OidcProviderRegistration>> ReadProvidersAsync(
        IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<NpgsqlDataSource>() is not null)
        {
            await services.GetRequiredService<ConfigurationRuntimeRefresh>().RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        var options = services.GetRequiredService<IOptionsMonitor<OidcAuthenticationOptions>>().CurrentValue;
        return options.Enabled
            ? OidcProviderCatalog.GetProviders(options, services.GetService<IOidcRuntimeProviderSource>())
            : [];
    }
}
