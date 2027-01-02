// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Hosting.UnitTests.Source.Infrastructure.Services;

public sealed class TemporaryDirectoriesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("honua-temp-directories-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [UnitTest]
    public void Prepare_BothDirectoriesAreMissing_CreatesThemForTheOwnerOnly()
    {
        var tempPath = Path.Join(_root, "tmpdir");
        var storage = Path.Join(tempPath, "storage");

        TemporaryDirectories.Prepare(tempPath, storage).Should().BeEmpty();

        foreach (var directory in new[] { tempPath, storage })
        {
            Directory.Exists(directory).Should().BeTrue();
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(directory).Should().Be(PrivateTempFile.OwnerDirectory);
            }
        }
    }

    [UnitTest]
    public void StorageDirectory_ByDefault_IsThisUsersDirectoryUnderTheTempPath()
    {
        var directory = new TemporaryFileOptions().StorageDirectory;

        Path.GetDirectoryName(directory).Should().Be(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Path.GetFileName(directory).Should().Be($"honua-temp-{Environment.UserName}");
    }

    [UnitTest]
    public void Prepare_StorageDirectoryBelongsToAnotherUser_ReportsThatSetting()
    {
        // The root directory is owned by root; only a non-root process can prove the refusal.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var fault = TemporaryDirectories.Prepare(_root, "/").Should().ContainSingle().Which;

        fault.Setting.Should().Be(TemporaryDirectories.StorageSetting);
        fault.Exception.Should().BeOfType<InvalidOperationException>();
    }

    [UnitTest]
    public void Prepare_TempPathCannotBeCreated_StillPreparesTheStorageDirectory()
    {
        var file = Path.Join(_root, "file");
        File.WriteAllText(file, string.Empty);
        var storage = Path.Join(_root, "storage");

        var faults = TemporaryDirectories.Prepare(Path.Join(file, "tmpdir"), storage);

        faults.Should().ContainSingle().Which.Setting.Should().Be(TemporaryDirectories.TempPathSetting);
        Directory.Exists(storage).Should().BeTrue();
    }

    [UnitTest]
    public void Prepare_ExistingTempPathIsReadOnly_ReportsThatSetting()
    {
        // Root can write to a read-only directory.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var tempPath = Directory.CreateDirectory(Path.Join(_root, "read-only"), UnixFileMode.UserRead | UnixFileMode.UserExecute).FullName;

        var fault = TemporaryDirectories.Prepare(tempPath, Path.Join(_root, "storage")).Should().ContainSingle().Which;

        fault.Setting.Should().Be(TemporaryDirectories.TempPathSetting);
        fault.Exception.Should().BeOfType<UnauthorizedAccessException>();
    }

    [UnitTest]
    public void Prepare_DiskIsFull_ReportsTheDirectoryOnIt()
    {
        var storage = Path.Join(_root, "storage");

        var faults = TemporaryDirectories.Prepare(_root, storage, directory =>
        {
            if (directory == storage)
            {
                throw new IOException("No space left on device", 28);
            }
        });

        faults.Should().ContainSingle().Which.Setting.Should().Be(TemporaryDirectories.StorageSetting);
    }

    [UnitTest]
    public void Prepare_UsableDirectories_LeavesNoFileBehind()
    {
        var storage = Path.Join(_root, "storage");

        TemporaryDirectories.Prepare(_root, storage).Should().BeEmpty();

        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [UnitTest]
    public void PrepareAtStartup_StorageDirectoryIsEmpty_LetsTheServerStart()
    {
        using var provider = CreateProvider(options => options.StorageDirectory = string.Empty);

        FluentActions.Invoking(() => TemporaryDirectories.PrepareAtStartup(provider)).Should().NotThrow();
    }

    [UnitTest]
    public void PrepareAtStartup_AnotherSettingIsInvalid_IsNotReportedAsAnUnusableDirectory()
    {
        using var provider = CreateProvider(_ => throw new InvalidOperationException("MaxFileCount is not a number."));

        FluentActions.Invoking(() => TemporaryDirectories.PrepareAtStartup(provider))
            .Should().Throw<InvalidOperationException>().WithMessage("MaxFileCount*");
    }

    private static ServiceProvider CreateProvider(Action<TemporaryFileOptions> configure)
        => new ServiceCollection().AddLogging().Configure(configure).BuildServiceProvider();
}
