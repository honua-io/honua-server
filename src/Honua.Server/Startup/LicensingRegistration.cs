// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Extensions;
using Honua.Infrastructure.Licensing;
using Honua.Server.Features.HealthCheck;
using Honua.Server.Features.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Startup;

internal static class LicensingRegistration
{
    public static IServiceCollection AddHonuaLicensing(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.Configure<LicenseOptions>(
            configuration.GetSection(LicenseOptions.SectionName));
        var mode = LicenseOptions.ParseMode(configuration[$"{LicenseOptions.SectionName}:Mode"]);
        var devGrantEdition = configuration[$"{LicenseOptions.SectionName}:DevGrantEdition"];
        if (DevGrantRefusal(configuration, environment) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        if (mode == LicenseMode.Disabled)
        {
            services.AddSingleton<DisabledLicenseService>();
            services.AddSingleton<ILicenseOperationPolicy>(sp => sp.GetRequiredService<DisabledLicenseService>());
            services.AddSingleton<ILicenseEntitlementService>(sp => sp.GetRequiredService<DisabledLicenseService>());
            services.AddSingleton<ILicenseStatusProvider>(sp => sp.GetRequiredService<DisabledLicenseService>());
            services.AddSingleton<ILicenseManager>(sp => sp.GetRequiredService<DisabledLicenseService>());
        }
        else
        {
            AddEnabledLicensing(services, configuration);
            // Test/dev only; preserve the explicit entitlement override for enabled licensing.
            if (!string.IsNullOrWhiteSpace(devGrantEdition) &&
                Enum.TryParse<HonuaEdition>(devGrantEdition, ignoreCase: true, out var grantEdition))
            {
                services.AddSingleton<ILicenseEntitlementService>(sp =>
                    new DevLicenseEntitlementService(grantEdition, sp.GetService<ILogger<DevLicenseEntitlementService>>()));
            }
        }

        services.TryAddSingleton<LicenseDeepProbeCheck>();

        // Named HTTP clients for identity provider connectivity tests with resilience.
        services.AddResilientHttpClient(
            "IdentityProviderTest",
            "identity-provider-test",
            HttpResiliencePolicies.FastApiDefaults,
            configureHandler: PublicHealthCheckHttpHandler.Create);
        services.AddResilientHttpClient(
            "AdminAuthOidc",
            "admin-auth-oidc",
            HttpResiliencePolicies.FastApiDefaults)
            .ConfigurePrimaryHttpMessageHandler(provider => OidcBackchannelHttpHandler.CreateForOidc(
                new OidcBackchannelHandlerOptions
                {
                    Environment = environment,
                    GetOidcOptions = () => provider.GetService<Microsoft.Extensions.Options.IOptions<OidcAuthenticationOptions>>()?.Value,
                    RuntimeProviders = provider.GetService<IOidcRuntimeProviderSource>(),
                }));

        return services;
    }

    private static void AddEnabledLicensing(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ILicenseSignatureVerifier, MlDsaLicenseSignatureVerifier>();

        // Register the provider-specific license-content secret resolvers so the license
        // service can load a signed envelope from a secret store (AWS Secrets Manager via
        // aws:secretsmanager:, Azure Key Vault via azure:keyvault:) using
        // Licensing:LicenseContentSecretRef. The AWSSDK / Azure SDK surfaces stay confined to
        // Honua.Aws / Honua.Azure (cloud-SDK isolation contract); the cloud-neutral pipeline
        // consumes only the ILicenseContentSecretResolver abstraction, iterates every registered
        // resolver and dispatches by reference prefix. Paid startup refuses when no valid source resolves.
#if !HONUA_EXCLUDE_AWS
        Honua.Cloud.Aws.Features.Licensing.AwsLicenseSecretResolverServiceCollectionExtensions
            .AddAwsLicenseSecretResolver(services, configuration);
#endif
#if !HONUA_EXCLUDE_AZURE
        Honua.Licensing.AzureLicenseSecretResolverServiceCollectionExtensions
            .AddAzureLicenseSecretResolver(services, configuration);
#endif

        services.TryAddSingleton<ILicenseAlertNotifier, Honua.Alerts.Ops.OpsLicenseAlertNotifier>();
        services.AddSingleton(CreateFileBackedLicenseService);
        services.AddSingleton<ILicenseOperationPolicy>(sp =>
            sp.GetRequiredService<FileBackedLicenseService>());
        services.AddSingleton<ILicenseEntitlementService>(sp =>
            sp.GetRequiredService<FileBackedLicenseService>());
        services.AddSingleton<ILicenseStatusProvider>(sp =>
            sp.GetRequiredService<FileBackedLicenseService>());
        services.AddSingleton<ILicenseManager>(sp =>
            sp.GetRequiredService<FileBackedLicenseService>());
        services.AddHostedService(sp =>
            sp.GetRequiredService<FileBackedLicenseService>());
    }

    private static FileBackedLicenseService CreateFileBackedLicenseService(IServiceProvider sp)
        => new(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<LicenseOptions>>(),
            sp.GetRequiredService<ILicenseSignatureVerifier>(),
            new LicenseServiceCollaborators
            {
                Logger = sp.GetRequiredService<ILogger<FileBackedLicenseService>>(),
                SecretResolvers = sp.GetServices<ILicenseContentSecretResolver>(),
                TimeProvider = sp.GetService<TimeProvider>(),
                AlertNotifier = sp.GetService<ILicenseAlertNotifier>(),
                OptionsMonitor = sp.GetService<Microsoft.Extensions.Options.IOptionsMonitor<LicenseOptions>>(),
            });

    // The dev-grant guard applies in every mode, including Disabled, and allows only the
    // Development and Test environments so a renamed production environment cannot use it.
    // The entry point reports a refusal through StartupRefusal before registration.
    internal static string? DevGrantRefusal(IConfiguration configuration, IHostEnvironment environment)
    {
        var devGrantEdition = configuration[$"{LicenseOptions.SectionName}:DevGrantEdition"];
        return string.IsNullOrWhiteSpace(devGrantEdition) || IsDevGrantEnvironment(environment)
            ? null
            : $"{LicenseOptions.SectionName}:DevGrantEdition is a test/dev-only license override and is accepted " +
              $"only in the Development and Test environments (current: '{environment.EnvironmentName}'); it would " +
              "bypass every edition gate without a signed license. Remove it or install a signed license.";
    }

    internal static bool IsDevGrantEnvironment(IHostEnvironment environment) =>
        environment.IsDevelopment() || environment.IsEnvironment("Test");
}
