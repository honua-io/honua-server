// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.Server.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Startup;

public sealed class RetiredConfigurationTests
{
    [UnitTheory]
    [InlineData("ArcGisRest:Enabled", "false")]
    [InlineData("ArcGisRest:TimeoutSeconds", "30")]
    public void RegisterInfrastructureServices_RetiredSectionPresent_RefusesToStartAndNamesTheNewSection(string key, string value)
    {
        var configuration = Configuration((key, value));

        var register = () => InfrastructureCompositionRoot.RegisterInfrastructureServices(new ServiceCollection(), configuration);

        register.Should().Throw<InvalidOperationException>()
            .WithMessage("*'ArcGisRest' configuration section was renamed to 'GeoServicesRest'*");
    }

    [UnitTheory]
    [InlineData("HONUA_OPENTELEMETRY", "false", "*Tracing__Enabled*")]
    [InlineData("HONUA_OBSERVABILITY", "true", "*Observability__Prometheus__Path*")]
    [InlineData("Limits:Imports:BatchSize", "200", "*Import__Limits__BatchSize*")]
    [InlineData("Limits:Imports:MaxPreviewFeatures", "50", "*Import__Limits__MaxPreviewFeatures*")]
    [InlineData("Limits:Imports:MaxPreviewSize", "1048576", "*Import__Limits__MaxPreviewSizeBytes*")]
    public void RegisterInfrastructureServices_RemovedSettingPresent_RefusesToStartAndNamesTheReplacement(
        string key, string value, string expectedGuidance)
    {
        var configuration = Configuration((key, value));

        var register = () => InfrastructureCompositionRoot.RegisterInfrastructureServices(new ServiceCollection(), configuration);

        register.Should().Throw<InvalidOperationException>()
            .WithMessage($"*'{key}' setting was removed*")
            .WithMessage(expectedGuidance);
    }

    [UnitTest]
    public void ThrowIfRetiredSettingPresent_OnlyCurrentSettings_Accepts()
    {
        var configuration = Configuration(
            ("GeoServicesRest:Enabled", "false"),
            ("Tracing:Enabled", "false"),
            ("Import:Limits:BatchSize", "200"),
            ("Limits:Imports:MaxImportSize", "104857600"));

        var check = () => RetiredConfiguration.ThrowIfRetiredSettingPresent(configuration);

        check.Should().NotThrow();
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] settings)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value)))
            .Build();
}
