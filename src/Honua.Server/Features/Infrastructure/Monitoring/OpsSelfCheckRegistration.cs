// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.FileStorage;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Infrastructure.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Infrastructure.Monitoring;

internal static class OpsSelfCheckRegistration
{
    public static void AddOpsSelfChecks(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient(OpsSelfCheckSource.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(PublicHealthCheckHttpHandler.Create);
        services.AddSingleton(sp => new OpsSelfCheckEnvironment(
            sp.GetService<ManagedKeyRingProtection>(),
            OpsSelfCheckEnvironment.ReadVersion())
        {
            AlertSubscription = OpsNoticesUseOnlyTheAlertTopic(sp) ? sp.GetService<IAlertSubscriptionHealthReader>() : null,
            ObjectStorage = sp.GetService<ObjectStorageGeoprocessingOutputStoreHealthCheck>(),
            TemporaryFiles = sp.GetService<IOptions<TemporaryFileOptions>>()?.Value,
            AuthenticationFailureLimiter = sp.GetService<IAuthenticationFailureLimiter>(),
            AuthenticationFailureLedger = sp.GetService<IAuthenticationFailureLedger>(),
            AlertDeliveryHealth = sp.GetService<IAlertDeliveryHealthTracker>(),
            AlertDeliverySelfChecks = sp.GetServices<IAlertDeliverySelfCheck>().ToArray(),
            Logger = sp.GetService<ILogger<OpsSelfCheckSource>>(),
        });
        services.AddSingleton<IOpsSelfCheckSource>(sp => new OpsSelfCheckSource(
            sp.GetRequiredService<IHttpClientFactory>(),
            cancellationToken => ReadProvidersAsync(sp, cancellationToken),
            sp.GetRequiredService<OpsSelfCheckEnvironment>()));
        services.AddSingleton<OpsSelfChecks>();
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService<OpsSelfCheckSampler>();
        }
    }

    // When another channel also carries operations notices, an unconfirmed topic does not mean they reach nobody.
    private static bool OpsNoticesUseOnlyTheAlertTopic(IServiceProvider services)
    {
        var ops = services.GetService<IOptions<AlertOptions>>()?.Value.Ops;
        if (ops is not { Enabled: true })
        {
            return false;
        }
        var channels = ops.Channels
            .Select(name => AlertChannelNames.TryParse(name, out var channel) ? channel : (AlertChannelType?)null)
            .OfType<AlertChannelType>()
            .Distinct()
            .ToArray();
        return channels is [AlertChannelType.AwsSns];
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
