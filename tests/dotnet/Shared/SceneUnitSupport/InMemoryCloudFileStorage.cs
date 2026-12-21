// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

[SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "PinnedSceneObjectStore derives from it in the projects that link both files.")]
internal class InMemoryCloudFileStorage : ICloudFileStorage
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private int _downloadCount;
    private readonly TimeSpan _downloadDelay;

    public InMemoryCloudFileStorage(TimeSpan? downloadDelay = null, string? objectKeyPrefix = null)
    {
        _downloadDelay = downloadDelay ?? TimeSpan.Zero;
        ObjectKeyPrefix = objectKeyPrefix;
    }

    public string? ObjectKeyPrefix { get; }

    public int DownloadCount => Volatile.Read(ref _downloadCount);

    public IReadOnlyCollection<string> Keys => _objects.Keys.ToArray();

    public void Put(string key, byte[] bytes) => _objects[key] = bytes;

    public virtual CloudStorageProvider Provider => CloudStorageProvider.Local;

    // When set, every upload is refused with this result instead of being stored.
    public UploadResult? UploadFailure { get; set; }

    // Runs before each write, so a test can fail or cancel part way through a scene.
    public Action<FileUploadRequest>? BeforeUpload { get; set; }

    public bool RefuseDeletes { get; set; }

    // Runs before each delete, so a test can make one slow or fail it.
    public Func<string, Task>? BeforeDelete { get; set; }

    public async Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        BeforeUpload?.Invoke(request);
        if (UploadFailure is { } failure)
        {
            return failure;
        }
        var key = request.ObjectKeyOverride
            ?? throw new InvalidOperationException("Scene uploads must supply an ObjectKeyOverride.");

        using var buffer = new MemoryStream();
        await request.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        _objects[key] = bytes;

        var cloudFile = new CloudFile
        {
            FileId = key,
            FileName = request.FileName,
            StoragePath = key,
            ContentType = request.ContentType,
            SizeBytes = bytes.Length,
            UploadedAt = DateTimeOffset.UtcNow,
            Provider = CloudStorageProvider.Local
        };
        return UploadResult.CreateSuccess(cloudFile);
    }

    public async Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _downloadCount);
        if (_downloadDelay > TimeSpan.Zero)
        {
            await Task.Delay(_downloadDelay, cancellationToken).ConfigureAwait(false);
        }
        return _objects.TryGetValue(fileId, out var bytes) ? bytes : null;
    }

    protected bool TryGetBytes(string fileId, out byte[] bytes) => _objects.TryGetValue(fileId, out bytes!);

    public virtual Task<Stream?> DownloadIfMatchAsync(string fileId, string expectedETag, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public virtual Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
        // Ownership of the MemoryStream transfers to the caller via the returned Stream;
        // the caller reads and disposes it, so it is intentionally not disposed here.
        => Task.FromResult<Stream?>(
            _objects.TryGetValue(fileId, out var bytes) ? new Honua.TestKit.CallerOwnedMemoryStream(bytes, writable: false) : null);

    public Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.ContainsKey(fileId));

    public async Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
    {
        if (BeforeDelete is { } beforeDelete)
        {
            await beforeDelete(fileId).ConfigureAwait(false);
        }

        return !RefuseDeletes && _objects.TryRemove(fileId, out _);
    }

    // Unused by the scene asset path.
    public Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public virtual Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<CloudFile>> ListFilesAsync(
        string? folder = null,
        int maxResults = 1000,
        bool includeMetadata = true,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<string?> GetPresignedUrlAsync(
        string fileId,
        TimeSpan? expiresIn = null,
        CancellationToken cancellationToken = default)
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
