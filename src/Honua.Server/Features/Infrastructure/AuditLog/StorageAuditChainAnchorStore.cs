// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.ObjectStorage;

namespace Honua.Server.Features.Infrastructure.AuditLog;

internal sealed class StorageAuditChainAnchorStore : IAuditChainAnchorStore
{
    private const string HeadFileName = "head.json";
    private const int MaxAnchorBytes = 4096;
    private const int MaxWriteAttempts = 3;

    private readonly ICloudFileStorage _storage;
    private readonly string _headKey;

    public StorageAuditChainAnchorStore(ICloudFileStorage storage, string folder)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _storage = storage;
        _headKey = $"{folder.Trim().Trim('/')}/{HeadFileName}";
    }

    public async Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var content = await _storage.DownloadBytesAsync(_headKey, cancellationToken).ConfigureAwait(false);
        return content is null ? null : Parse(content);
    }

    // Each attempt reads the stored head and its ETag and replaces it only if the stored head is unchanged, so a
    // server that verified an older head cannot overwrite one published meanwhile by another server.
    public async Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var (stored, etag) = await ReadWithETagAsync(cancellationToken).ConfigureAwait(false);
            if (stored is not null && anchor.IsBehind(stored))
            {
                return false;
            }

            if (await TryReplaceAsync(anchor, etag, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        throw new InvalidOperationException("The audit chain head kept changing while it was being published.");
    }

    private async Task<(AuditChainAnchor? Stored, string? ETag)> ReadWithETagAsync(CancellationToken cancellationToken)
    {
        var metadata = await _storage.GetMetadataAsync(_headKey, cancellationToken).ConfigureAwait(false);
        if (metadata?.ETag is not { Length: > 0 } etag)
        {
            return (null, null);
        }

        try
        {
            await using var stream = await _storage.DownloadIfMatchAsync(_headKey, etag, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return (null, null);
            }

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return (Parse(buffer.ToArray()), etag);
        }
        catch (CloudFileRevisionChangedException)
        {
            // Replaced between the two reads: the conditional write below fails and the next attempt rereads.
            return (null, etag);
        }
    }

    private async Task<bool> TryReplaceAsync(AuditChainAnchor anchor, string? expectedETag, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream(anchor.ToJsonUtf8());
        var result = await _storage.UploadIfMatchAsync(
            new FileUploadRequest
            {
                Content = content,
                FileName = HeadFileName,
                ContentType = "application/json",
                CachePolicy = StoredObjectCachePolicy.NotShared,
                SizeBytes = content.Length,
                TimeToLive = null,
                ObjectKeyOverride = _headKey,
                Metadata = ImmutableDictionary<string, string>.Empty,
            },
            expectedETag,
            cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    private static AuditChainAnchor Parse(byte[] content)
    {
        if (content.Length > MaxAnchorBytes)
        {
            throw new InvalidDataException("The published audit chain head is larger than an anchor.");
        }

        return AuditChainAnchor.TryParse(content)
            ?? throw new InvalidDataException("The published audit chain head is not an anchor.");
    }
}

internal sealed class AuditChainAnchorServerFolders(string folder) : IObjectStorageServerFolders
{
    public IEnumerable<string> Folders => [folder];
}
