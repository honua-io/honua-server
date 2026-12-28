// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.FileStorage;

public sealed class LocalStorageDurabilityValidationTests
{
    [UnitTest]
    public void AddCloudFileStorage_WhenOnlyCreateDirectoryConfigured_NormalizesBasePathConsistently()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FileStorage:Provider"] = "Local",
                ["FileStorage:LocalStorage:CreateDirectoryIfNotExists"] = "true"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCloudFileStorage(configuration);
        using var provider = services.BuildServiceProvider();

        var expectedBasePath = LocalStorageDurability.ResolveEffectiveBasePath(configuration);
        provider.GetRequiredService<IOptions<LocalStorageOptions>>().Value.BasePath.Should().Be(expectedBasePath);
        provider.GetRequiredService<IOptions<CloudStorageOptions>>().Value.LocalStorage!.BasePath.Should().Be(expectedBasePath);
    }

    [UnitTest]
    public void ConfigurationValidation_ProductionWithOmittedLocalBasePath_RefusesDefaultTemporaryPath()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=db;Database=honua;Username=honua;Password=secret",
                ["FileStorage:Provider"] = "Local"
            })
            .Build();

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().Contain(message => message.Contains("FileStorage:LocalStorage:BasePath", StringComparison.Ordinal));
    }
}
