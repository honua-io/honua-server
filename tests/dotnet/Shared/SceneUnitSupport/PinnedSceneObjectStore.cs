// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

// An object store that only answers reads pinned to the ETag its own metadata call returned, as S3 does with If-Match.
internal sealed class PinnedSceneObjectStore : InMemoryCloudFileStorage, ICloudRangeReader
{
    internal const string Bucket = "scene-store-bucket";

    private static readonly DateTimeOffset StoredAt = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    internal readonly record struct ObjectRead(string Key, long Offset, long Length);

    public override CloudStorageProvider Provider { get; }

    public PinnedSceneObjectStore(CloudStorageProvider provider = CloudStorageProvider.AwsS3) => Provider = provider;

    public ConcurrentQueue<string> MetadataReads { get; } = new();

    public ConcurrentQueue<ObjectRead> ContentReads { get; } = new();

    public Action<string>? AfterMetadataRead { get; set; }

    public Exception? ReadFailure { get; set; }

    public bool OmitETags { get; set; }

    public override Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        MetadataReads.Enqueue(fileId);
        if (!TryGetBytes(fileId, out var bytes))
        {
            return Task.FromResult<CloudFile?>(null);
        }

        var file = new CloudFile
        {
            FileId = fileId,
            FileName = Path.GetFileName(fileId),
            StoragePath = fileId,
            ContentType = "application/octet-stream",
            SizeBytes = bytes.Length,
            UploadedAt = StoredAt,
            ETag = OmitETags ? null : ETagOf(bytes),
            Provider = Provider
        };
        AfterMetadataRead?.Invoke(fileId);
        return Task.FromResult<CloudFile?>(file);
    }

    public override Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Scene content was read without pinning its revision.");

    public override Task<Stream?> DownloadIfMatchAsync(string fileId, string expectedETag, CancellationToken cancellationToken = default)
        => Task.FromResult<Stream?>(OpenPinned(fileId, expectedETag, range: null));

    public Task<Stream> ReadRangeStreamAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string expectedETag,
        CancellationToken cancellationToken = default)
        => bucket == Bucket
            ? Task.FromResult<Stream>(OpenPinned(key, expectedETag, (offset, length)) ?? throw new FileNotFoundException())
            : throw new InvalidOperationException($"Unexpected bucket '{bucket}'.");

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Scene content was read without pinning its revision.");

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Scene content was read without pinning its revision.");

    public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    private static string ETagOf(byte[] bytes) => $"\"{Convert.ToHexStringLower(SHA256.HashData(bytes))}\"";

    private Honua.TestKit.CallerOwnedMemoryStream? OpenPinned(string key, string expectedETag, (long Offset, int Length)? range)
    {
        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        if (!TryGetBytes(key, out var bytes))
        {
            return null;
        }

        if (ETagOf(bytes) != expectedETag)
        {
            throw new CloudFileRevisionChangedException();
        }

        var (offset, length) = range ?? (0, bytes.Length);
        ContentReads.Enqueue(new ObjectRead(key, offset, length));
        return new Honua.TestKit.CallerOwnedMemoryStream(bytes, (int)offset, length);
    }
}
