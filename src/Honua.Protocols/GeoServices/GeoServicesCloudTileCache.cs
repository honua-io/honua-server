// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Caching;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesCloudTileCache
{
    private const string ProtocolTag = "geoservices";

    internal readonly record struct Hit(byte[] Data, string ContentType);

    internal static async Task<Hit?> TryReadAsync(
        ICloudFileStorage? storage,
        CloudStorageOptions? storageOptions,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var hit = await CloudTileCache.TryReadAsync(
            new CloudTileCacheReadRequest
            {
                Storage = storage,
                StorageOptions = storageOptions,
                ObjectKey = objectKey,
                Protocol = ProtocolTag
            },
            cancellationToken).ConfigureAwait(false);
        return hit is { } value ? new Hit(value.Data, value.ContentType) : null;
    }

    internal static Task TryWriteAsync(
        ICloudFileStorage? storage,
        CloudStorageOptions? storageOptions,
        string objectKey,
        byte[] data,
        string contentType,
        string fileName,
        ImmutableDictionary<string, string> metadata,
        CancellationToken cancellationToken)
        => CloudTileCache.TryWriteAsync(new CloudTileCacheWriteRequest
        {
            Storage = storage,
            StorageOptions = storageOptions,
            ObjectKey = objectKey,
            Data = data,
            ContentType = contentType,
            FileName = fileName,
            Metadata = metadata
        }, cancellationToken);

    internal static string BuildObjectKey(CloudStorageOptions? storageOptions, params string[] segments)
        => CloudTileCache.BuildObjectKey(storageOptions, segments);

    internal static string Hash(string value)
        => CloudTileCache.Hash(value);
}
