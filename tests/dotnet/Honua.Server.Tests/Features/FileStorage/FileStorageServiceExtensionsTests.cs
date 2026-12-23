// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    [UnitTest]
    public void AddCloudFileStorage_AwsS3Provider_StagesUploadsInS3()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FileStorage:Provider"] = "AwsS3",
                ["FileStorage:AwsS3:BucketName"] = "staging",
                ["FileStorage:AwsS3:Region"] = "us-west-2",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCloudFileStorage(configuration);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IStagedContentStore>().Should().BeOfType<AwsS3StagedContentStore>();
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
    [InlineData("/tmp/honua/storage")]
    [InlineData("/var/tmp/honua")]
    [InlineData("/tmp")]
    public void IsTemporary_TemporaryDirectory_IsRecognised(string basePath)
    {
        LocalStorageDurability.IsTemporary(basePath).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("/var/lib/honua/storage")]
    [InlineData("/tmpdata/honua")]
    public void IsTemporary_LastingDirectory_IsNotTemporary(string basePath)
    {
        LocalStorageDurability.IsTemporary(basePath).Should().BeFalse();
    }
}
