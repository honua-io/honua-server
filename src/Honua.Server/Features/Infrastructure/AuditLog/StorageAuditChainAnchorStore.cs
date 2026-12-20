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
        if (content is null)
        {
            return null;
        }

        if (content.Length > MaxAnchorBytes)
        {
            throw new InvalidDataException("The published audit chain head is larger than an anchor.");
        }

        return AuditChainAnchor.TryParse(content)
            ?? throw new InvalidDataException("The published audit chain head is not an anchor.");
    }

    public async Task WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        using var content = new MemoryStream(anchor.ToJsonUtf8());
        var result = await _storage.UploadAsync(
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
            cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException("The audit chain head could not be published to object storage.");
        }
    }
}

internal sealed class AuditChainAnchorServerFolders(string folder) : IObjectStorageServerFolders
{
    public IEnumerable<string> Folders => [folder];
}
