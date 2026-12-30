// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ConfigurationOptionsValidatorOidcTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public void ValidateAllOptions_AzureAdEnabledWithEmptyExplicitLists_Succeeds()
    {
        using var provider = BuildProvider(oidc =>
        {
            oidc.AzureAd = new AzureAdProviderOptions
            {
                Enabled = true,
                TenantId = "00000000-0000-0000-0000-000000000001",
                ClientId = "00000000-0000-0000-0000-000000000002",
                Instance = "https://login.microsoftonline.com/",
            };
            oidc.TokenValidation.ValidateIssuer = true;
            oidc.TokenValidation.ValidateAudience = true;
            oidc.TokenValidation.ValidIssuers = [];
            oidc.TokenValidation.ValidAudiences = [];
        });

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: true);

        errors.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void ValidateAllOptions_AzureAdEnabledWithoutTenantId_ReportsError()
    {
        using var provider = BuildProvider(oidc =>
        {
            oidc.AzureAd = new AzureAdProviderOptions
            {
                Enabled = true,
                TenantId = string.Empty,
                ClientId = "00000000-0000-0000-0000-000000000002",
                Instance = "https://login.microsoftonline.com/",
            };
        });

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: true);

        errors.Should().ContainSingle(error => error.Contains("AzureAd:TenantId", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void ValidateAllOptions_PublicSurfacePlaneInProductionWithoutAdminCredentials_Succeeds()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServerSurfacePlaneOptions.ConfigurationKey] = "Public",
            })
            .Build();
        using var provider = BuildProvider(_ => { }, configuration);

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void ValidateAllOptions_RegisteredPublicSurfacePlaneInProductionWithoutAdminCredentials_Succeeds()
    {
        using var provider = BuildProvider(_ => { }, surfacePlane: ServerSurfacePlaneSelection.Public);

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().BeEmpty();
    }

    [UnitTheory]
    [Operation(Operations.Configuration)]
    [InlineData("All")]
    [InlineData("Admin")]
    public void ValidateAllOptions_AdminIncludingSurfacePlaneInProductionWithoutAdminCredentials_ReportsError(string surfacePlane)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServerSurfacePlaneOptions.ConfigurationKey] = surfacePlane,
            })
            .Build();
        using var provider = BuildProvider(_ => { }, configuration);

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().ContainSingle(error => error.Contains("HONUA_ADMIN_PASSWORD", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void ValidateAllOptions_UnconfiguredSurfacePlaneInProductionWithoutAdminCredentials_ReportsError()
    {
        using var provider = BuildProvider(_ => { });

        var errors = ConfigurationOptionsValidator.ValidateAllOptions(
            provider,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().ContainSingle(error => error.Contains("HONUA_ADMIN_PASSWORD", StringComparison.Ordinal));
    }

    private static ServiceProvider BuildProvider(
        Action<OidcAuthenticationOptions> configureOidc,
        IConfiguration? configuration = null,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        var services = new ServiceCollection();
        if (configuration is not null)
        {
            services.AddSingleton(configuration);
        }

        if (surfacePlane is not null)
        {
            services.AddSingleton(surfacePlane);
        }

        services.Configure(configureOidc);
        services.Configure<ApiKeyAuthenticationOptions>(_ => { });
        services.Configure<PerformanceMonitoringOptions>(_ => { });
        services.Configure<AdaptiveSamplingOptions>(options =>
        {
            options.Load.CpuThreshold = 70.0;
            options.Load.MemoryThreshold = 70.0;
        });
        return services.BuildServiceProvider();
    }
}
