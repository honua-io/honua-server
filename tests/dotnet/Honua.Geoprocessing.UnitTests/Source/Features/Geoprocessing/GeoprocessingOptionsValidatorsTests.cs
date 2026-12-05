// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing.UnitTests.Features.Geoprocessing;

public sealed class GeoprocessingOptionsValidatorsTests
{
    [UnitTheory]
    [InlineData("Geoprocessing:Executors:ResultRetention", "00:00:30", "GeoprocessingExecutorOptions.ResultRetention must be between 1 minute and 30 days")]
    [InlineData("Geoprocessing:CustomCode:JobTimeout", "1.00:00:01", "CustomCodeOptions.JobTimeout must be between 1 minute and 24 hours")]
    [InlineData("Geoprocessing:CustomCode:TokenGrace", "00:00:10", "CustomCodeOptions.TokenGrace must be between 30 seconds and 1 hour")]
    [InlineData("ExecutionAdmission:RateWindowSeconds", "0", "RateWindowSeconds must be between 1 and 3600")]
    public void AddGeoprocessing_OutOfRangeSetting_FailsOptionsValidation(string key, string value, string message)
    {
        using var provider = BuildProvider(new Dictionary<string, string?> { [key] = value });

        var resolveAll = () =>
        {
            _ = provider.GetRequiredService<IOptions<GeoprocessingExecutorOptions>>().Value;
            _ = provider.GetRequiredService<IOptions<CustomCodeOptions>>().Value;
            _ = provider.GetRequiredService<IOptions<ExecutionAdmissionOptions>>().Value;
        };

        resolveAll.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(message);
    }

    [UnitTest]
    public void AddGeoprocessing_DefaultSettings_PassOptionsValidation()
    {
        using var provider = BuildProvider([]);

        provider.GetRequiredService<IOptions<GeoprocessingExecutorOptions>>().Value.ResultRetention
            .Should().Be(TimeSpan.FromDays(7));
        provider.GetRequiredService<IOptions<CustomCodeOptions>>().Value.TokenGrace
            .Should().Be(TimeSpan.FromMinutes(5));
        provider.GetRequiredService<IOptions<ExecutionAdmissionOptions>>().Value.RateWindowSeconds
            .Should().BePositive();
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(configuration);
        return services.BuildServiceProvider();
    }
}
