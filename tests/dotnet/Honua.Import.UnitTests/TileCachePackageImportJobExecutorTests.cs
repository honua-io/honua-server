// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Import.TileCachePackage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Import.UnitTests;

public sealed class TileCachePackageImportJobExecutorTests
{
    [UnitTest]
    public void IsPermanentPackageFailure_TransientIoException_ReturnsFalse()
    {
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new IOException("storage reset"))
            .Should().BeFalse();
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new EndOfStreamException("truncated"))
            .Should().BeTrue();
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new InvalidDataException("corrupt"))
            .Should().BeTrue();
    }

    [UnitTest]
    public async Task StagePackageAsync_StorageIoException_PropagatesWithoutDeletingStagedFile()
    {
        var storage = new StubCloudFileStorage { DownloadException = new IOException("transient network error") };
        var services = new ServiceCollection()
            .AddSingleton<ICloudFileStorage>(storage)
            .BuildServiceProvider();
        var tempPath = Path.Join(Path.GetTempPath(), $"honua-tpk-test-{Guid.NewGuid():N}.tmp");
        try
        {
            var staging = new TileCachePackageImportJobExecutor.PackageStaging(
                services,
                new TileCachePackageImportJobRequest
                {
                    JobId = "job-1",
                    PackageFileId = "staged-1",
                    FileName = "sample.tpkx",
                    TilesetId = "tileset-1",
                },
                tempPath);

            var act = () => TileCachePackageImportJobExecutor.StagePackageAsync(staging, CancellationToken.None);

            await act.Should().ThrowAsync<IOException>();
            storage.DeleteCalls.Should().Be(0);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [UnitTest]
    public async Task StagePackageAsync_MissingStagedPackage_ReturnsFailureMessage()
    {
        var storage = new StubCloudFileStorage();
        var services = new ServiceCollection()
            .AddSingleton<ICloudFileStorage>(storage)
            .BuildServiceProvider();
        var tempPath = Path.Join(Path.GetTempPath(), $"honua-tpk-test-{Guid.NewGuid():N}.tmp");
        try
        {
            var staging = new TileCachePackageImportJobExecutor.PackageStaging(
                services,
                new TileCachePackageImportJobRequest
                {
                    JobId = "job-2",
                    PackageFileId = "missing-1",
                    FileName = "sample.tpkx",
                    TilesetId = "tileset-1",
                },
                tempPath);

            var failure = await TileCachePackageImportJobExecutor.StagePackageAsync(staging, CancellationToken.None);

            failure.Should().Be("The staged package is no longer available.");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private sealed class StubCloudFileStorage : ICloudFileStorage
    {
        public CloudStorageProvider Provider => CloudStorageProvider.Local;

        public IOException? DownloadException { get; init; }

        public int DeleteCalls { get; private set; }

        public Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
            => DownloadException is not null
                ? Task.FromException<Stream?>(DownloadException)
                : Task.FromResult<Stream?>(null);

        public Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            return Task.FromResult(true);
        }

        public Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<CloudFile>> ListFilesAsync(
            string? folder = null,
            int maxResults = 1000,
            bool includeMetadata = true,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetPresignedUrlAsync(string fileId, TimeSpan? expiresIn = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(
            string fileName,
            string contentType,
            TimeSpan? expiresIn = null,
            string? folder = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
