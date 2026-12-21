// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Core.Features.Raster.ZarrParser;

// The root version is the provider identity of the first root metadata object the extractor reads,
// so a rewritten store root yields a new version and cached metadata can be discarded.
public static class ZarrRootVersion
{
    private static readonly string[] RootMetadataKeys = ["zarr.json", ".zmetadata", ".zgroup"];

    public static async Task<string?> ResolveAsync(
        ICloudRangeReader reader,
        string bucket,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(rootPath);

        var normalizedRoot = rootPath.Trim().TrimEnd('/');
        foreach (var segment in RootMetadataKeys)
        {
            var key = ZarrMetadataExtractor.JoinKey(normalizedRoot, segment);
            var identity = await TryReadIdentityAsync(reader, bucket, key, cancellationToken).ConfigureAwait(false);
            if (identity.Found)
            {
                return identity.Version is null ? null : segment + "#" + identity.Version;
            }
        }

        return null;
    }

    private static async Task<(bool Found, string? Version)> TryReadIdentityAsync(
        ICloudRangeReader reader,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await reader.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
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
