// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection("Unit")]
public class LocalFileStorageTests : IAsyncLifetime, IDisposable
{
    private readonly string _testBasePath;
    private readonly LocalFileStorage _storage;
    private readonly IUploadProgressStore _progressStore;
    private bool _disposed;

    public LocalFileStorageTests()
    {
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk
        // (the GUID-suffixed second segment can never be an absolute path).
        _testBasePath = Path.Join(Path.GetTempPath(), $"honua-test-{Guid.NewGuid():N}");
        var options = Options.Create(new LocalStorageOptions
        {
            BasePath = _testBasePath,
            CreateDirectoryIfNotExists = true
        });
        _progressStore = Substitute.For<IUploadProgressStore>();
        _storage = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, _progressStore);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        Dispose();
        return Task.CompletedTask;
    }

    [UnitTest]
    public void Provider_ShouldReturnLocal()
    {
        // Assert
        _storage.Provider.Should().Be(CloudStorageProvider.Local);
    }

    [UnitTest]
    public async Task UploadAsync_WithStreamContent_ShouldCreateFile()
    {
        // Arrange
        var content = "Hello, World! This is a test file."u8.ToArray();
        using var stream = new MemoryStream(content);
        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "test.txt",
            ContentType = "text/plain",
            SizeBytes = content.Length
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.File.Should().NotBeNull();
        result.File!.FileName.Should().Be("test.txt");
        result.File.ContentType.Should().Be("text/plain");
        result.File.SizeBytes.Should().Be(content.Length);
        result.File.ContentHash.Should().NotBeNullOrEmpty();
        result.File.Provider.Should().Be(CloudStorageProvider.Local);
    }

    [UnitTest]
    public async Task UploadAsync_WithTenant_PreservesOwnerInStoredProgress()
    {
        var recorded = new System.Collections.Concurrent.ConcurrentQueue<UploadProgress>();
        _progressStore.SetProgressAsync(Arg.Any<string>(), Arg.Any<UploadProgress>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                recorded.Enqueue(call.ArgAt<UploadProgress>(1));
                return Task.CompletedTask;
            });
        using var content = new MemoryStream("tenant upload"u8.ToArray());
        var result = await _storage.UploadAsync(new FileUploadRequest
        {
            TenantId = "tenant-a",
            Content = content,
            FileName = "tenant.txt",
            ContentType = "text/plain",
            SizeBytes = content.Length,
            Progress = Substitute.For<IProgress<UploadProgress>>()
        });

        result.Success.Should().BeTrue();
        recorded.Should().NotBeEmpty();
        recorded.Should().Contain(progress => progress.Status == OperationStatus.Completed);
        recorded.Should().OnlyContain(progress => progress.TenantId == "tenant-a");
    }

    [UnitTest]
    public async Task UploadAsync_WithNonSeekableStreamAndNoSize_ShouldSucceed()
    {
        // Arrange
        var content = "Non-seekable stream content"u8.ToArray();
        await using var stream = new NonSeekableStream(new MemoryStream(content));
        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "non-seekable.txt",
            ContentType = "text/plain"
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.File.Should().NotBeNull();
        result.File!.SizeBytes.Should().Be(content.Length);
    }

    [UnitTest]
    public async Task UploadAsync_WithTraversalFolder_ShouldFail()
    {
        // Arrange
        var content = "Traversal test content"u8.ToArray();
        using var stream = new MemoryStream(content);
        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "test.txt",
            ContentType = "text/plain",
            SizeBytes = content.Length,
            Folder = "../escape"
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Folder");
    }

    [UnitTest]
    public async Task UploadAsync_WithAbsoluteFolder_ShouldFail()
    {
        // Arrange
        var content = "Absolute folder test content"u8.ToArray();
        using var stream = new MemoryStream(content);
        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "test.txt",
            ContentType = "text/plain",
            SizeBytes = content.Length,
            // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
            Folder = Path.Join(Path.GetTempPath(), "honua-absolute")
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Folder");
    }

    [UnitTest]
    public async Task UploadAsync_WithByteArray_ShouldCreateFile()
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("GeoJSON content here");
        var request = new ByteArrayUploadRequest
        {
            Content = content,
            FileName = "test.geojson",
            ContentType = "application/geo+json"
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.File.Should().NotBeNull();
        result.File!.FileName.Should().Be("test.geojson");
    }

    [UnitTest]
    public async Task DownloadAsync_ExistingFile_ShouldReturnContent()
    {
        // Arrange
        var originalContent = "Test content for download";
        var uploadResult = await UploadTestFileAsync(originalContent);

        // Act
        await using var stream = await _storage.DownloadAsync(uploadResult.File!.FileId);

        // Assert
        stream.Should().NotBeNull();
        using var reader = new StreamReader(stream!);
        var downloadedContent = await reader.ReadToEndAsync();
        downloadedContent.Should().Be(originalContent);
    }

    [UnitTest]
    public async Task DownloadAsync_NonExistingFile_ShouldReturnNull()
    {
        // Act
        var stream = await _storage.DownloadAsync("non-existing-file-id");

        // Assert
        stream.Should().BeNull();
    }

    [UnitTest]
    public async Task DownloadBytesAsync_ExistingFile_ShouldReturnBytes()
    {
        // Arrange
        var originalContent = "Binary content test";
        var uploadResult = await UploadTestFileAsync(originalContent);

        // Act
        var bytes = await _storage.DownloadBytesAsync(uploadResult.File!.FileId);

        // Assert
        bytes.Should().NotBeNull();
        Encoding.UTF8.GetString(bytes!).Should().Be(originalContent);
    }

    [UnitTest]
    public async Task DeleteAsync_ExistingFile_ShouldRemoveFile()
    {
        // Arrange
        var uploadResult = await UploadTestFileAsync("To be deleted");

        // Act
        var deleted = await _storage.DeleteAsync(uploadResult.File!.FileId);

        // Assert
        deleted.Should().BeTrue();

        var exists = await _storage.ExistsAsync(uploadResult.File.FileId);
        exists.Should().BeFalse();
    }

    [UnitTest]
    public async Task DeleteAsync_NonExistingFile_ShouldReturnFalse()
    {
        // Act
        var deleted = await _storage.DeleteAsync("non-existing-id");

        // Assert
        deleted.Should().BeFalse();
    }

    [UnitTest]
    public async Task DeleteIfMatchAsync_ConcurrentReplacement_WaitsAndPreservesNewGeneration()
    {
        const string objectKey = "tiles/layer/0/0/0.png";
        var originalBytes = "old-generation"u8.ToArray();
        await using (var originalContent = new MemoryStream(originalBytes))
        {
            var original = await _storage.UploadAsync(new FileUploadRequest
            {
                Content = originalContent,
                FileName = "tile.png",
                ContentType = "image/png",
                SizeBytes = originalBytes.Length,
                ObjectKeyOverride = objectKey,
            });
            original.Success.Should().BeTrue();

            var replacementBytes = "new-generation"u8.ToArray();
            await using var replacementContent = new GatedReadStream(replacementBytes);
            var replacementTask = _storage.UploadAsync(new FileUploadRequest
            {
                Content = replacementContent,
                FileName = "tile.png",
                ContentType = "image/png",
                SizeBytes = replacementBytes.Length,
                ObjectKeyOverride = objectKey,
            });

            await replacementContent.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
            var staleDelete = _storage.DeleteIfMatchAsync(objectKey, original.File!.ETag!);

            await Task.Delay(100);
            staleDelete.IsCompleted.Should().BeFalse(
                "a delete for the old ETag must serialize with an in-progress replacement at the same deterministic key");

            replacementContent.ReleaseRead();
            var replacement = await replacementTask;
            replacement.Success.Should().BeTrue();
            (await staleDelete).Should().BeFalse();

            var bytes = await _storage.DownloadBytesAsync(objectKey);
            bytes.Should().Equal(replacementBytes);
            (await _storage.GetMetadataAsync(objectKey))!.ETag.Should().Be(replacement.File!.ETag);
        }
    }

    [UnitTest]
    public async Task DownloadAsync_DuringReplacement_WaitsForCompletePublishedGeneration()
    {
        const string objectKey = "artifacts/interleaved-revision.bin";
        await UploadObjectAsync(objectKey, "original-generation"u8.ToArray());
        var replacementBytes = "replacement-content"u8.ToArray();
        await using var replacementContent = new GatedReadStream(replacementBytes);
        var replacement = _storage.UploadAsync(new FileUploadRequest
        {
            Content = replacementContent,
            FileName = "tile.png",
            ContentType = "image/png",
            SizeBytes = replacementBytes.Length,
            ObjectKeyOverride = objectKey
        });
        await replacementContent.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        var download = _storage.DownloadBytesAsync(objectKey);
        try
        {
            download.IsCompleted.Should().BeFalse(
                "metadata and content acquisition must serialize with publication");
        }
        finally
        {
            replacementContent.ReleaseRead();
            (await replacement).Success.Should().BeTrue();
        }
        (await download).Should().Equal(replacementBytes);
    }

    [UnitTest]
    public async Task DownloadAsync_OpenGeneration_AllowsConcurrentReadersAndReplacementWithoutMixingBytes()
    {
        const string objectKey = "artifacts/leased-revision.bin";
        var originalBytes = "original-generation"u8.ToArray();
        var replacementBytes = "replacement-content"u8.ToArray();
        var original = await UploadObjectAsync(objectKey, originalBytes);
        await using var first = (await _storage.DownloadIfMatchAsync(objectKey, original.File!.ETag!))!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var second = (await _storage.DownloadIfMatchAsync(
            objectKey, original.File.ETag!, deadline.Token))!;

        var replacement = await UploadObjectAsync(objectKey, replacementBytes)
            .WaitAsync(TimeSpan.FromSeconds(5));
        replacement.Success.Should().BeTrue();
        var staleRead = async () => await _storage.DownloadIfMatchAsync(objectKey, original.File.ETag!);
        await staleRead.Should().ThrowAsync<CloudFileRevisionChangedException>();

        using var firstBody = new MemoryStream();
        await first.CopyToAsync(firstBody);
        firstBody.ToArray().Should().Equal(originalBytes);
        using var secondBody = new MemoryStream();
        await second.CopyToAsync(secondBody);
        secondBody.ToArray().Should().Equal(originalBytes);
        await using var current = (await _storage.DownloadIfMatchAsync(objectKey, replacement.File!.ETag!))!;
        using var currentBody = new MemoryStream();
        await current.CopyToAsync(currentBody);
        currentBody.ToArray().Should().Equal(replacementBytes);
    }

    [UnitTest]
    public async Task UploadAsync_ReusedCallerUploadId_CreatesDistinctGenerationValidators()
    {
        const string objectKey = "artifacts/reused-upload-id.bin";
        const string uploadId = "caller-retries-this-upload";
        await using var original = new MemoryStream("original-generation"u8.ToArray());
        var first = await _storage.UploadAsync(new FileUploadRequest
        {
            UploadId = uploadId,
            Content = original,
            FileName = "artifact.bin",
            ContentType = "application/octet-stream",
            ObjectKeyOverride = objectKey
        });
        await using var replacement = new MemoryStream("replacement-content"u8.ToArray());
        var second = await _storage.UploadAsync(new FileUploadRequest
        {
            UploadId = uploadId,
            Content = replacement,
            FileName = "artifact.bin",
            ContentType = "application/octet-stream",
            ObjectKeyOverride = objectKey
        });
        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        second.File!.ETag.Should().NotBe(first.File!.ETag);
        var read = async () => await _storage.DownloadIfMatchAsync(objectKey, first.File.ETag!);
        await read.Should().ThrowAsync<CloudFileRevisionChangedException>();
    }

    [UnitTest]
    public async Task DownloadIfMatchAsync_ReplacedGeneration_RefusesStaleFullAndRangeSource()
    {
        const string objectKey = "artifacts/conditional-revision.bin";
        var original = await UploadObjectAsync(objectKey, "original-generation"u8.ToArray());
        var replacement = await UploadObjectAsync(objectKey, "replacement-content"u8.ToArray());
        var action = async () => await _storage.DownloadIfMatchAsync(objectKey, original.File!.ETag!);
        await action.Should().ThrowAsync<CloudFileRevisionChangedException>();

        var stream = (await _storage.DownloadIfMatchAsync(objectKey, replacement.File!.ETag!))!;
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        output.ToArray().Should().Equal("replacement-content"u8.ToArray());
        await stream.DisposeAsync();
        await stream.DisposeAsync();
        stream.Dispose();
        (await UploadObjectAsync(objectKey, "third-generation-ok"u8.ToArray())).Success.Should().BeTrue();
    }

    [UnitTest]
    public async Task UploadAsync_FailedReplacement_PreservesPublishedGenerationAndRestartMetadata()
    {
        const string objectKey = "artifacts/revision-consistency.bin";
        var originalBytes = "original-generation"u8.ToArray();
        var original = await UploadObjectAsync(objectKey, originalBytes);
        original.Success.Should().BeTrue();

        await using var failingContent = new GatedReadStream("replacement-content"u8.ToArray(), failOnRead: true);
        failingContent.ReleaseRead();
        var failed = await _storage.UploadAsync(new FileUploadRequest
        {
            Content = failingContent,
            FileName = "tile.png",
            ContentType = "image/png",
            SizeBytes = originalBytes.Length,
            ObjectKeyOverride = objectKey
        });

        failed.Success.Should().BeFalse();
        (await _storage.DownloadBytesAsync(objectKey)).Should().Equal(originalBytes,
            "failed replacement input must never truncate the published generation");
        (await _storage.GetMetadataAsync(objectKey))!.ETag.Should().Be(original.File!.ETag);
        var restarted = CreateStorage(_testBasePath);
        (await restarted.DownloadBytesAsync(objectKey)).Should().Equal(originalBytes);
        (await restarted.GetMetadataAsync(objectKey))!.ETag.Should().Be(original.File.ETag);
        Directory.EnumerateFiles(_testBasePath, "*.pending", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.EnumerateFiles(_testBasePath, "*", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    [UnitTest]
    public async Task UploadAsync_CancelledReplacement_PreservesPublishedGeneration()
    {
        const string objectKey = "artifacts/cancelled-revision.bin";
        var originalBytes = "original-generation"u8.ToArray();
        var original = await UploadObjectAsync(objectKey, originalBytes);
        await using var replacementContent = new GatedReadStream("replacement-content"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        var replacement = _storage.UploadAsync(new FileUploadRequest
        {
            Content = replacementContent,
            FileName = "tile.png",
            ContentType = "image/png",
            SizeBytes = originalBytes.Length,
            ObjectKeyOverride = objectKey
        }, cancellation.Token);
        await replacementContent.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var action = async () => await replacement;
        await action.Should().ThrowAsync<OperationCanceledException>();
        (await _storage.DownloadBytesAsync(objectKey)).Should().Equal(originalBytes);
        (await _storage.GetMetadataAsync(objectKey))!.ETag.Should().Be(original.File!.ETag);
        Directory.EnumerateFiles(_testBasePath, "*.pending", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.EnumerateFiles(_testBasePath, "*", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    [UnitTest]
    public async Task UploadIfMatchAsync_StaleValidator_PreservesNewGeneration()
    {
        const string objectKey = "tiles/layer/0/0/1.png";
        var original = await UploadObjectAsync(objectKey, "old-generation"u8.ToArray());
        var replacementBytes = "new-generation"u8.ToArray();
        var replacement = await UploadObjectAsync(objectKey, replacementBytes);

        await using var staleContent = new MemoryStream("stale-writer"u8.ToArray());
        var staleUpload = await _storage.UploadIfMatchAsync(new FileUploadRequest
        {
            Content = staleContent,
            FileName = "tile.png",
            ContentType = "image/png",
            SizeBytes = staleContent.Length,
            ObjectKeyOverride = objectKey,
        }, original.File!.ETag);

        staleUpload.Success.Should().BeFalse();
        (await _storage.DownloadBytesAsync(objectKey)).Should().Equal(replacementBytes);
        (await _storage.GetMetadataAsync(objectKey))!.ETag.Should().Be(replacement.File!.ETag);
    }

    [UnitTest]
    public async Task UploadBatchAsync_MultipleFiles_ShouldUploadAll()
    {
        // Arrange
        var files = new List<BatchFileItem>
        {
            CreateBatchFileItem("shapefile.shp", "application/octet-stream", "SHP content"),
            CreateBatchFileItem("shapefile.dbf", "application/octet-stream", "DBF content"),
            CreateBatchFileItem("shapefile.shx", "application/octet-stream", "SHX content")
        };

        var request = new BatchUploadRequest
        {
            Files = files,
            Folder = "shapefiles"
        };

        // Act
        var result = await _storage.UploadBatchAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.UploadedFiles.Should().HaveCount(3);
        result.FailedFiles.Should().BeEmpty();
        result.TotalFiles.Should().Be(3);
    }

    [UnitTest]
    public async Task DeleteBatchAsync_ExistingBatch_ShouldDeleteAllFiles()
    {
        // Arrange
        var files = new List<BatchFileItem>
        {
            CreateBatchFileItem("file1.txt", "text/plain", "Content 1"),
            CreateBatchFileItem("file2.txt", "text/plain", "Content 2")
        };

        var request = new BatchUploadRequest { Files = files };
        var uploadResult = await _storage.UploadBatchAsync(request);

        // Act
        var deletedCount = await _storage.DeleteBatchAsync(uploadResult.BatchId);

        // Assert
        deletedCount.Should().Be(2);

        foreach (var file in uploadResult.UploadedFiles)
        {
            var exists = await _storage.ExistsAsync(file.FileId);
            exists.Should().BeFalse();
        }
    }

    [UnitTest]
    public async Task GetMetadataAsync_ExistingFile_ShouldReturnMetadata()
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("Test");
        var metadata = ImmutableDictionary<string, string>.Empty
            .Add("source", "test")
            .Add("format", "geojson");

        using var stream = new MemoryStream(content);
        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "metadata-test.json",
            ContentType = "application/json",
            Metadata = metadata
        };

        var uploadResult = await _storage.UploadAsync(request);

        // Act
        var fileMetadata = await _storage.GetMetadataAsync(uploadResult.File!.FileId);

        // Assert
        fileMetadata.Should().NotBeNull();
        fileMetadata!.FileName.Should().Be("metadata-test.json");
        fileMetadata.Metadata.Should().ContainKey("source");
        fileMetadata.Metadata["source"].Should().Be("test");
    }

    [UnitTest]
    public async Task ExistsAsync_ExistingFile_ShouldReturnTrue()
    {
        // Arrange
        var uploadResult = await UploadTestFileAsync("Test content");

        // Act
        var exists = await _storage.ExistsAsync(uploadResult.File!.FileId);

        // Assert
        exists.Should().BeTrue();
    }

    [UnitTest]
    public async Task ExistsAsync_NonExistingFile_ShouldReturnFalse()
    {
        // Act
        var exists = await _storage.ExistsAsync("non-existing-id");

        // Assert
        exists.Should().BeFalse();
    }

    [UnitTest]
    public async Task ListFilesAsync_WithFiles_ShouldReturnFilesList()
    {
        // Arrange
        await UploadTestFileAsync("File 1", "folder1");
        await UploadTestFileAsync("File 2", "folder1");
        await UploadTestFileAsync("File 3", "folder2");

        // Act
        var allFiles = await _storage.ListFilesAsync();
        var folder1Files = await _storage.ListFilesAsync("folder1");

        // Assert
        allFiles.Should().HaveCountGreaterOrEqualTo(3);
        folder1Files.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task ListFilesAsync_SiblingPrefixFolder_ExcludesSiblingPrefixFiles()
    {
        await UploadTestFileAsync("Job 1 file", "job-1");
        await UploadTestFileAsync("Job 10 file", "job-10");
        await UploadTestFileAsync("Job 1 other file", "job-1-other");

        var files = await _storage.ListFilesAsync("job-1");

        files.Should().HaveCount(1);
        files[0].StoragePath.Should().StartWith("job-1/");
    }

    [UnitTest]
    public async Task ListFilesAsync_RootedOrTraversalFolder_ThrowsArgumentException()
    {
        var actTraversal = () => _storage.ListFilesAsync("../escape");
        var actRooted = () => _storage.ListFilesAsync("/etc");

        await actTraversal.Should().ThrowAsync<ArgumentException>();
        await actRooted.Should().ThrowAsync<ArgumentException>();
    }

    [UnitTest]
    public async Task GetPresignedUrlAsync_ExistingFile_ShouldReturnUrl()
    {
        // Arrange
        var uploadResult = await UploadTestFileAsync("Test for presigned URL");

        // Act
        var url = await _storage.GetPresignedUrlAsync(uploadResult.File!.FileId);

        // Assert
        url.Should().NotBeNullOrEmpty();
        url.Should().StartWith("file:///");
    }

    [UnitTest]
    public async Task GetPresignedUploadUrlAsync_ShouldReturnUrlAndFileId()
    {
        // Act
        var result = await _storage.GetPresignedUploadUrlAsync(
            "future-file.json",
            "application/json");

        // Assert
        result.Should().NotBeNull();
        result!.Value.Url.Should().NotBeNullOrEmpty();
        result!.Value.FileId.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public async Task GetPresignedUrlAsync_WithRelativeBasePath_ShouldReturnAbsoluteFileUrl()
    {
        // Arrange
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var relativeBasePath = Path.Join("tmp", $"honua-relative-{Guid.NewGuid():N}");
        var storage = CreateStorage(relativeBasePath);

        try
        {
            var content = "relative base path content"u8.ToArray();
            using var stream = new MemoryStream(content);
            var uploadResult = await storage.UploadAsync(new FileUploadRequest
            {
                Content = stream,
                FileName = "relative.txt",
                ContentType = "text/plain",
                SizeBytes = content.Length
            });

            // Act
            var url = await storage.GetPresignedUrlAsync(uploadResult.File!.FileId);

            // Assert
            url.Should().NotBeNullOrEmpty();
            Uri.TryCreate(url, UriKind.Absolute, out var uri).Should().BeTrue();
            uri!.Scheme.Should().Be(Uri.UriSchemeFile);
        }
        finally
        {
            DeleteDirectoryIfExists(Path.GetFullPath(relativeBasePath));
        }
    }

    [UnitTest]
    public async Task GetPresignedUploadUrlAsync_WithRelativeBasePath_ShouldReturnAbsoluteFileUrl()
    {
        // Arrange
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var relativeBasePath = Path.Join("tmp", $"honua-relative-{Guid.NewGuid():N}");
        var storage = CreateStorage(relativeBasePath);

        try
        {
            // Act
            var result = await storage.GetPresignedUploadUrlAsync("relative-upload.txt", "text/plain");

            // Assert
            result.Should().NotBeNull();
            Uri.TryCreate(result!.Value.Url, UriKind.Absolute, out var uri).Should().BeTrue();
            uri!.Scheme.Should().Be(Uri.UriSchemeFile);
            result!.Value.FileId.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            DeleteDirectoryIfExists(Path.GetFullPath(relativeBasePath));
        }
    }

    [UnitTest]
    public async Task UploadAsync_WithTimeToLive_ShouldSetExpiration()
    {
        // Arrange
        var ttl = TimeSpan.FromHours(1);
        var content = Encoding.UTF8.GetBytes("Temporary file");
        using var stream = new MemoryStream(content);

        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "temp.txt",
            ContentType = "text/plain",
            TimeToLive = ttl
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.File!.ExpiresAt.Should().NotBeNull();
        result.File.ExpiresAt.Should().BeCloseTo(
            DateTimeOffset.UtcNow.Add(ttl),
            TimeSpan.FromMinutes(1));
    }

    [UnitTest]
    public async Task CleanupExpiredFilesAsync_WithExpiredFiles_ShouldRemoveThem()
    {
        // Arrange - Create a file with very short TTL
        var content = Encoding.UTF8.GetBytes("Expiring soon");
        using var stream = new MemoryStream(content);

        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "expiring.txt",
            ContentType = "text/plain",
            TimeToLive = TimeSpan.FromMilliseconds(1) // Very short TTL
        };

        var uploadResult = await _storage.UploadAsync(request);
        await Task.Delay(50); // Wait for file to expire

        // Act
        var cleanedCount = await _storage.CleanupExpiredFilesAsync();

        // Assert
        cleanedCount.Should().BeGreaterOrEqualTo(1);

        var exists = await _storage.ExistsAsync(uploadResult.File!.FileId);
        exists.Should().BeFalse();
    }

    [UnitTest]
    public async Task CleanupExpiredFilesAsync_PreUpgradeMetadataWithoutETag_RemovesExpiredGeneration()
    {
        var basePath = Path.Join(Path.GetTempPath(), $"honua-legacy-etag-{Guid.NewGuid():N}");
        try
        {
            var originalStorage = CreateStorage(basePath);
            var content = "legacy generation"u8.ToArray();
            await using var stream = new MemoryStream(content);
            var upload = await originalStorage.UploadAsync(new FileUploadRequest
            {
                Content = stream,
                FileName = "legacy.txt",
                ContentType = "text/plain",
                TimeToLive = TimeSpan.FromMilliseconds(1),
            });

            var legacyMetadata = upload.File! with { ETag = null, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
            var metadataPath = Path.Join(basePath, ".metadata", $"{legacyMetadata.FileId}.json");
            await File.WriteAllTextAsync(
                metadataPath,
                JsonSerializer.Serialize(legacyMetadata, FileStorageJsonContext.Default.CloudFile));

            var upgradedStorage = CreateStorage(basePath);
            (await upgradedStorage.GetMetadataAsync(legacyMetadata.FileId))!.ETag.Should().StartWith("legacy-");
            (await upgradedStorage.CleanupExpiredFilesAsync()).Should().Be(1);
            (await upgradedStorage.ExistsAsync(legacyMetadata.FileId)).Should().BeFalse();
        }
        finally
        {
            DeleteDirectoryIfExists(basePath);
        }
    }

    [UnitTest]
    public async Task UploadAsync_WithFolder_ShouldOrganizeCorrectly()
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("Organized file");
        using var stream = new MemoryStream(content);

        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = "organized.txt",
            ContentType = "text/plain",
            Folder = "imports/2024"
        };

        // Act
        var result = await _storage.UploadAsync(request);

        // Assert
        result.Success.Should().BeTrue();
        result.File!.StoragePath.Should().Contain("imports");
    }

    private async Task<UploadResult> UploadTestFileAsync(string content, string? folder = null)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        using var stream = new MemoryStream(bytes);

        var request = new FileUploadRequest
        {
            Content = stream,
            FileName = $"test-{Guid.NewGuid():N}.txt",
            ContentType = "text/plain",
            Folder = folder
        };

        return await _storage.UploadAsync(request);
    }

    private async Task<UploadResult> UploadObjectAsync(string objectKey, byte[] content)
    {
        await using var stream = new MemoryStream(content);
        return await _storage.UploadAsync(new FileUploadRequest
        {
            Content = stream,
            FileName = "tile.png",
            ContentType = "image/png",
            SizeBytes = content.LongLength,
            ObjectKeyOverride = objectKey
        });
    }

    private static LocalFileStorage CreateStorage(string basePath)
    {
        var options = Options.Create(new LocalStorageOptions
        {
            BasePath = basePath,
            CreateDirectoryIfNotExists = true
        });
        var progressStore = Substitute.For<IUploadProgressStore>();
        return new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, progressStore);
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        Directory.Delete(path, recursive: true);
    }

    private static BatchFileItem CreateBatchFileItem(string fileName, string contentType, string content)
    {
        return new BatchFileItem
        {
            Content = new MemoryStream(Encoding.UTF8.GetBytes(content)),
            FileName = fileName,
            ContentType = contentType
        };
    }

    private sealed class GatedReadStream(byte[] content, bool failOnRead = false) : Stream
    {
        private readonly MemoryStream _inner = new(content);
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gateEntered;

        public Task ReadStarted => _readStarted.Task;

        public void ReleaseRead() => _releaseRead.TrySetResult();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The storage upload path must use asynchronous reads.");

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _gateEntered, 1) == 0)
            {
                _readStarted.TrySetResult();
                await _releaseRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (failOnRead)
            {
                throw new IOException("Injected replacement input failure.");
            }

            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (Directory.Exists(_testBasePath))
            {
                Directory.Delete(_testBasePath, recursive: true);
            }
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Best-effort teardown: swallow any failure deleting the temp directory (e.g. a
            // handle still open on another thread) so it never fails/masks the test outcome.
        }

        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
