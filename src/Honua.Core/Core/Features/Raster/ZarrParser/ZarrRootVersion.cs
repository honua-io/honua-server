// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct ZarrStoreRoot(string Bucket, string RootPath);

// The root version names the first root metadata object found (zarr.json, then .zmetadata, then .zgroup)
// and a fixed-length digest of its provider version and ETag, so a rewritten store root yields a new
// version that fits the catalog column whatever length the provider's identifiers have.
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
                return identity.Version is null ? null : segment + "#" + Digest(identity.Version);
            }
        }

        return null;
    }

    public static string Digest(string providerIdentity)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerIdentity)));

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
