// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.TestKit.Formats;

public sealed class InMemoryZarrRangeReader : ICloudRangeReader
{
    private readonly Dictionary<string, byte[]> _objects;

    public InMemoryZarrRangeReader(Dictionary<string, byte[]> objects)
    {
        _objects = objects;
    }

    public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        if (!_objects.TryGetValue(key, out var data))
        {
            throw new FileNotFoundException(key);
        }

        var startOffset = (int)offset;
        var available = data.Length - startOffset;
        if (available <= 0)
        {
            return Task.FromResult(System.Array.Empty<byte>());
        }
        var bytesToRead = System.Math.Min(length, available);
        var slice = new byte[bytesToRead];
        Buffer.BlockCopy(data, startOffset, slice, 0, bytesToRead);
        return Task.FromResult(slice);
    }

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        if (!_objects.TryGetValue(key, out var data))
        {
            throw new FileNotFoundException(key);
        }
        // Stream ownership transfers to the caller via the return value; the
        // reader consuming this stream is responsible for disposing it.
        return Task.FromResult<Stream>(new Honua.TestKit.CallerOwnedMemoryStream(data, (int)offset, System.Math.Min(length, data.Length - (int)offset)));
    }
    public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        if (!_objects.TryGetValue(key, out var data))
        {
            throw new FileNotFoundException(key);
        }
        return Task.FromResult((long)data.Length);
    }

    public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        if (!_objects.TryGetValue(key, out var data))
        {
            throw new FileNotFoundException(key);
        }

        return Task.FromResult(new CloudObjectMetadata
        {
            SizeBytes = data.Length,
            ETag = System.Convert.ToHexString(SHA256.HashData(data)),
        });
    }
}
