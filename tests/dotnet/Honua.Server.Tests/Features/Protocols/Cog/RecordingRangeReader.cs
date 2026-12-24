// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Server.Tests.Features.Protocols.Cog;

internal sealed record RangeRead(long Offset, int Length);

internal sealed class RecordingRangeReader(ICloudRangeReader inner) : ICloudRangeReader
{
    private readonly List<RangeRead> _reads = [];

    public IReadOnlyList<RangeRead> Reads
    {
        get { lock (_reads) { return _reads.ToArray(); } }
    }

    public void Reset()
    {
        lock (_reads) { _reads.Clear(); }
    }

    private void Record(long offset, int length)
    {
        lock (_reads) { _reads.Add(new RangeRead(offset, length)); }
    }

    public CloudStorageProvider Provider => inner.Provider;

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        Record(offset, length);
        return inner.ReadRangeAsync(bucket, key, offset, length, cancellationToken);
    }

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string expectedETag, CancellationToken cancellationToken = default)
    {
        Record(offset, length);
        return inner.ReadRangeAsync(bucket, key, offset, length, expectedETag, cancellationToken);
    }

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        Record(offset, length);
        return inner.ReadRangeStreamAsync(bucket, key, offset, length, cancellationToken);
    }

    public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
        => inner.GetObjectSizeAsync(bucket, key, cancellationToken);

    public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
        => inner.GetObjectMetadataAsync(bucket, key, cancellationToken);
}
