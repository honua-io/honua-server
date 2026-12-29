// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Hosting.UnitTests.Source.Infrastructure.Services;

public sealed class TemporaryFileEnsureDirectoriesTests
{
    [UnitTest]
    public void EnsureTempDirectories_CreatesConfiguredStorageDirectoryBeforeFirstRequest()
    {
        var root = Path.Join(Path.GetTempPath(), $"honua-temp-ensure-{Guid.NewGuid():N}");
        try
        {
            using var provider = CreateProvider(root);

            Directory.Exists(root).Should().BeFalse();

            TemporaryFileCleanupService.EnsureTempDirectories(provider);

            Directory.Exists(root).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [UnitTest]
    public void EnsureTempDirectories_StorageDirectoryCannotBeCreated_LetsTheServerStartAndStillRefusesTheDirectory()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var provider = CreateProvider(Path.Join(file, "storage"));

            var ensure = () => TemporaryFileCleanupService.EnsureTempDirectories(provider);
            var use = () => provider.GetRequiredService<FileSystemTemporaryFileService>();

            ensure.Should().NotThrow();
            use.Should().Throw<IOException>();
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static ServiceProvider CreateProvider(string storageDirectory)
    {
        var services = new ServiceCollection();
        services.AddHttpContextAccessor();
        services.AddLogging();
        services.Configure<TemporaryFileOptions>(options => options.StorageDirectory = storageDirectory);
        services.AddSingleton<FileSystemTemporaryFileService>();
        return services.BuildServiceProvider();
    }
}
