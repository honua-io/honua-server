// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Infrastructure.IO;

// The range reads every object-store provider shares: a provider only opens one range, and this class
// holds the response to the length that was asked for.
public abstract class BoundedCloudRangeReader : ICloudRangeReader
{
    public abstract CloudStorageProvider Provider { get; }

    protected abstract string ProviderLabel { get; }

    public Task<byte[]> ReadRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
        => ReadBytesAsync(
            new CloudObjectRange { Bucket = bucket, Key = key, Offset = offset, Length = length }, cancellationToken);

    public Task<byte[]> ReadRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        return ReadBytesAsync(
            new CloudObjectRange { Bucket = bucket, Key = key, Offset = offset, Length = length, ExpectedETag = expectedETag },
            cancellationToken);
    }

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        => ReadStreamAsync(
            new CloudObjectRange { Bucket = bucket, Key = key, Offset = offset, Length = length }, cancellationToken);

    public Task<Stream> ReadPinnedRangeStreamAsync(CloudObjectRange range, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(range);
        ArgumentException.ThrowIfNullOrWhiteSpace(range.ExpectedETag);
        return ReadStreamAsync(range, cancellationToken);
    }

    public abstract Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default);

    public abstract Task<CloudObjectMetadata> GetObjectMetadataAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default);

    // Opens the range. Disposing the returned body releases the provider response.
    protected abstract Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken);

    private async Task<byte[]> ReadBytesAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        var opened = await OpenRangeAsync(range, cancellationToken).ConfigureAwait(false);
        await using var body = opened.Body.ConfigureAwait(false);
        using var bytes = await CloudRangeReadHelper
            .ReadBoundedAsync(opened.Body, LimitOf(range, opened), cancellationToken)
            .ConfigureAwait(false);
        return bytes.ToArray();
    }

    private async Task<Stream> ReadStreamAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        var opened = await OpenRangeAsync(range, cancellationToken).ConfigureAwait(false);
        return CloudRangeReadHelper.LimitStream(opened.Body, LimitOf(range, opened));
    }

    private BoundedRangeReadOptions LimitOf(CloudObjectRange range, OpenedCloudRange opened)
        => new(range.Length, opened.ContentLength, ProviderLabel);
}

public sealed record OpenedCloudRange(Stream Body, long ContentLength);
