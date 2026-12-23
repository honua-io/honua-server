// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection("Unit")]
public sealed class LocalFileStorageDeleteErrorTests : IDisposable
{
    private readonly string _testBasePath;
    private readonly List<string> _lockedDirectories = [];
    private readonly LocalFileStorage _storage;
    private readonly IUploadProgressStore _progressStore;

    public LocalFileStorageDeleteErrorTests()
    {
        _testBasePath = Path.Join(Path.GetTempPath(), $"honua-local-delete-{Guid.NewGuid():N}");
        var options = Options.Create(new LocalStorageOptions
        {
            BasePath = _testBasePath,
            CreateDirectoryIfNotExists = true,
        });
        _progressStore = Substitute.For<IUploadProgressStore>();
        _storage = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, _progressStore);
    }

    [UnitTest]
    public async Task DeleteAsync_WhenFileDeleteFails_PropagatesExceptionAndRetainsIndexEntry()
    {
        var uploaded = await _storage.UploadAsync(new ByteArrayUploadRequest
        {
            Content = "payload"u8.ToArray(),
            FileName = "sample.bin",
            ContentType = "application/octet-stream",
            Folder = "locked",
        });
        uploaded.Success.Should().BeTrue();
        var file = uploaded.File!;
        LockParentDirectory(Path.Join(_testBasePath, file.StoragePath));

        await Assert.ThrowsAnyAsync<Exception>(() => _storage.DeleteAsync(file.FileId));
        (await _storage.ExistsAsync(file.FileId)).Should().BeTrue();
    }

    [UnitTest]
    public async Task DeleteAsync_WhenProgressCleanupFailsAfterFileDelete_ReturnsTrueAndRemovesIndexEntry()
    {
        var uploaded = await _storage.UploadAsync(new ByteArrayUploadRequest
        {
            Content = "payload"u8.ToArray(),
            FileName = "sample.bin",
            ContentType = "application/octet-stream",
        });
        uploaded.Success.Should().BeTrue();
        var fileId = uploaded.File!.FileId;
        _progressStore.DeleteProgressAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("progress store unavailable"));

        var deleted = await _storage.DeleteAsync(fileId);

        deleted.Should().BeTrue();
        (await _storage.ExistsAsync(fileId)).Should().BeFalse();
    }

    [UnitTest]
    public async Task DeleteBatchAsync_WhenDeleteFails_ReturnsZeroWithoutThrowing()
    {
        using var stream = new MemoryStream("locked"u8.ToArray());
        var batch = await _storage.UploadBatchAsync(new BatchUploadRequest
        {
            Folder = "locked-batch",
            Files =
            [
                new BatchFileItem
                {
                    Content = stream,
                    FileName = "first.bin",
                    ContentType = "application/octet-stream",
                },
            ],
        });
        batch.Success.Should().BeTrue();
        LockParentDirectory(Path.Join(_testBasePath, batch.UploadedFiles[0].StoragePath));

        var deleted = await _storage.DeleteBatchAsync(batch.BatchId);

        deleted.Should().Be(0);
    }

    private void LockParentDirectory(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        _lockedDirectories.Add(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    public void Dispose()
    {
        foreach (var directory in _lockedDirectories)
        {
            if (!OperatingSystem.IsWindows() && Directory.Exists(directory))
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (Directory.Exists(_testBasePath))
        {
            Directory.Delete(_testBasePath, recursive: true);
        }
    }
}
