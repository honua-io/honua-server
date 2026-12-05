// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection("Unit")]
public sealed class FileStorageServiceExtensionsTests
{
    [UnitTest]
    public void AddCloudFileStorage_WhenLocalStorageSectionMissing_DefaultsLocalStorageOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FileStorage:Provider"] = "Local"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCloudFileStorage(configuration);

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<CloudStorageOptions>>().Value;
        var storage = provider.GetRequiredService<ICloudFileStorage>();

        options.Provider.Should().Be(CloudStorageProvider.Local);
        options.LocalStorage.Should().NotBeNull();
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        options.LocalStorage!.BasePath.Should().Be(Path.Join(Path.GetTempPath(), "honua-storage"));
        options.LocalStorage.CreateDirectoryIfNotExists.Should().BeTrue();
        storage.Should().BeOfType<LocalFileStorage>();
    }

    [UnitTheory]
    [InlineData("S3")]
    [InlineData("1")]
    [InlineData("Blob")]
    public void AddCloudFileStorage_UnrecognisedProvider_RefusesNamingTheAcceptedValues(string configured)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FileStorage:Provider"] = configured })
            .Build();

        var register = () => new ServiceCollection().AddCloudFileStorage(configuration);

        register.Should().Throw<InvalidOperationException>()
            .WithMessage($"FileStorage:Provider '{configured}' is not a storage provider. Use one of: Local, AwsS3, AzureBlob.");
    }

    [UnitTheory]
    [InlineData(null, CloudStorageProvider.Local)]
    [InlineData("local", CloudStorageProvider.Local)]
    [InlineData(" awss3 ", CloudStorageProvider.AwsS3)]
    [InlineData("AzureBlob", CloudStorageProvider.AzureBlob)]
    public void Parse_AcceptedValue_ReturnsProvider(string? configured, CloudStorageProvider expected)
    {
        CloudStorageProviderSetting.Parse(configured).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("/tmp/honua/storage", true)]
    [InlineData("/var/tmp/honua", true)]
    [InlineData("/tmp", true)]
    [InlineData("/var/lib/honua/storage", false)]
    [InlineData("/tmpdata/honua", false)]
    public void IsTemporary_RecognisesTemporaryDirectories(string basePath, bool expected)
    {
        LocalStorageDurability.IsTemporary(basePath).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("Production", true)]
    [InlineData("Staging", true)]
    [InlineData("Development", false)]
    [InlineData("Test", false)]
    public void ThrowIfTemporary_RefusesTemporaryStorageOutsideDevelopment(string environmentName, bool refused)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        var basePath = Path.Join(Path.GetTempPath(), "honua-storage");

        var check = () => LocalStorageDurability.ThrowIfTemporary(basePath, environment);

        if (refused)
        {
            check.Should().Throw<InvalidOperationException>().WithMessage("*temporary directory*/var/lib/honua/storage*");
        }
        else
        {
            check.Should().NotThrow();
        }
    }

    [UnitTest]
    public void ThrowIfTemporary_AcceptsALastingPathInProduction()
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Production");

        var check = () => LocalStorageDurability.ThrowIfTemporary("/var/lib/honua/storage", environment);

        check.Should().NotThrow();
    }
}
