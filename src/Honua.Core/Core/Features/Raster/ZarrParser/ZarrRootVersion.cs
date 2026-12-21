// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

// The root version is the provider identity of the first root metadata object the extractor reads,
// so a rewritten store root yields a new version and cached metadata can be discarded.
public readonly record struct ZarrStoreRoot(string Bucket, string RootPath);

public static class ZarrRootVersion
{
    private static readonly string[] RootMetadataKeys = ["zarr.json", ".zmetadata", ".zgroup"];

    public static async Task<string?> ResolveAsync(
        ICloudRangeReader reader,
        ZarrStoreRoot root,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(root.RootPath);

        var normalizedRoot = root.RootPath.Trim().TrimEnd('/');
        foreach (var segment in RootMetadataKeys)
        {
            var key = ZarrMetadataExtractor.JoinKey(normalizedRoot, segment);
            var identity = await TryReadIdentityAsync(
                    () => reader.GetObjectMetadataAsync(root.Bucket, key, cancellationToken))
                .ConfigureAwait(false);
            if (identity.Found)
            {
                return identity.Version is null ? null : segment + "#" + identity.Version;
            }
        }

        return null;
    }

    private static async Task<(bool Found, string? Version)> TryReadIdentityAsync(
        Func<Task<CloudObjectMetadata>> readMetadata)
    {
        try
        {
            var metadata = await readMetadata().ConfigureAwait(false);
            return (true, metadata.Version is null && metadata.ETag is null
                ? null
                : metadata.Version + "|" + metadata.ETag);
        }
        catch (FileNotFoundException)
        {
            return (false, null);
        }
        catch (DirectoryNotFoundException)
        {
            return (false, null);
        }
    }
}
