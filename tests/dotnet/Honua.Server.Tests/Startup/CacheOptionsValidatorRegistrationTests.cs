// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Startup;

public sealed class CacheOptionsValidatorRegistrationTests
{
    [UnitTest]
    public void ConfigureCaching_RegistersCoreCacheOptionsValidator()
    {
        var configuration = BuildConfiguration();
        var services = CreateServices();
        InfrastructureCompositionRoot.ConfigureCaching(services, configuration);
        using var provider = services.BuildServiceProvider();

        var validators = provider.GetServices<IValidateOptions<CacheOptions>>().ToList();

        validators.Should().ContainSingle()
            .Which.Should().BeOfType<Honua.Core.Features.Caching.CacheOptionsValidator>();
    }

    [UnitTest]
    public void RegisterConfigurationValidators_RegistersCoreCacheOptionsValidator()
    {
        var services = CreateServices();
        StartupConfigurationHelpers.RegisterConfigurationValidators(services);
        using var provider = services.BuildServiceProvider();

        var validators = provider.GetServices<IValidateOptions<CacheOptions>>().ToList();

        validators.Should().ContainSingle()
            .Which.Should().BeOfType<Honua.Core.Features.Caching.CacheOptionsValidator>();
    }

    [UnitTest]
    public void StartupRegistration_WithBudgetBelowMaxEntryBytes_FailsValidationOnce()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Cache:ResponseCacheMaxBytes"] = "65536"
        });
        var services = CreateServices();
        InfrastructureCompositionRoot.ConfigureCaching(services, configuration);
        StartupConfigurationHelpers.RegisterConfigurationValidators(services);
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<CacheOptions>>().Value;
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().Contain(failure => failure.Contains("ResponseCacheMaxBytes", StringComparison.Ordinal));

        var validators = provider.GetServices<IValidateOptions<CacheOptions>>().ToList();
        validators.Should().ContainSingle()
            .Which.Should().BeOfType<Honua.Core.Features.Caching.CacheOptionsValidator>();
    }

    [UnitTest]
    public void StartupRegistration_WithShippedAppSettings_PassesValidation()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(RepositoryPaths.Resolve("src", "Honua.Server"))
            .AddJsonFile("appsettings.json", optional: false)
            .Build();
        var services = CreateServices();
        InfrastructureCompositionRoot.ConfigureCaching(services, configuration);
        StartupConfigurationHelpers.RegisterConfigurationValidators(services);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<CacheOptions>>().Value;

        options.Enabled.Should().BeTrue();
        options.KeyPrefix.Should().Be("honua:");
    }

    private static IConfiguration BuildConfiguration(IReadOnlyDictionary<string, string?>? settings = null)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();
    }

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services;
    }
}
