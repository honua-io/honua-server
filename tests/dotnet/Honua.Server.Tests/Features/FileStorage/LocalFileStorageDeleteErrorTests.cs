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
    public async Task DeleteAsync_WhenDeleteFails_PropagatesExceptionAndRetainsIndexEntry()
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

        await Assert.ThrowsAsync<IOException>(() => _storage.DeleteAsync(fileId));
        (await _storage.ExistsAsync(fileId)).Should().BeTrue();
    }

    [UnitTest]
    public async Task DeleteBatchAsync_WhenOneDeleteFails_ContinuesDeletingRemainingObjects()
    {
        using var firstStream = new MemoryStream("first"u8.ToArray());
        using var secondStream = new MemoryStream("second"u8.ToArray());
        var batch = await _storage.UploadBatchAsync(new BatchUploadRequest
        {
            Files =
            [
                new BatchFileItem
                {
                    Content = firstStream,
                    FileName = "first.bin",
                    ContentType = "application/octet-stream",
                },
                new BatchFileItem
                {
                    Content = secondStream,
                    FileName = "second.bin",
                    ContentType = "application/octet-stream",
                },
            ],
        });
        batch.Success.Should().BeTrue();
        var failingUploadId = batch.UploadedFiles[0].Metadata["UploadId"];
        _progressStore.DeleteProgressAsync(failingUploadId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("progress store unavailable"));

        var deleted = await _storage.DeleteBatchAsync(batch.BatchId);

        deleted.Should().Be(1);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testBasePath))
        {
            Directory.Delete(_testBasePath, recursive: true);
        }
    }
}
