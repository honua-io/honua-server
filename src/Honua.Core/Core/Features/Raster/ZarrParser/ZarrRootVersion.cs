// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct ZarrStoreRoot(string Bucket, string RootPath);

// Derives a bounded root version from provider version and ETag metadata: zarr.json for v3,
// .zmetadata for consolidated v2, or the combined root and array metadata identities for
// unconsolidated v2 stores whose static .zgroup never changes on array rewrites.
public static class ZarrRootVersion
{
    // Matches the reader's multiscale limit (32 levels x 64 variables + 32 level roots).
    private const int MaxDiscoveredPaths = 2080;
    private static readonly string[] ConsolidatedRootKeys = ["zarr.json", ".zmetadata"];

    private readonly record struct StoreReadContext(ICloudRangeReader Reader, ZarrStoreRoot Root);

    public static async Task<string?> ResolveAsync(
        ICloudRangeReader reader,
        ZarrStoreRoot root,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(root.RootPath);

        var context = new StoreReadContext(reader, new ZarrStoreRoot(root.Bucket, root.RootPath.Trim().TrimEnd('/')));
        foreach (var segment in ConsolidatedRootKeys)
        {
            var identity = await TryReadObjectIdentityAsync(context, segment, cancellationToken)
                .ConfigureAwait(false);
            if (identity.Found)
            {
                return identity.Version is null ? null : segment + "#" + Digest(identity.Version);
            }
        }

        return await ResolveUnconsolidatedV2Async(context, cancellationToken).ConfigureAwait(false);
    }

    public static string Digest(string providerIdentity)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerIdentity)));

    private static async Task<string?> ResolveUnconsolidatedV2Async(
        StoreReadContext context,
        CancellationToken cancellationToken)
    {
        var groupIdentity = await TryReadObjectIdentityAsync(context, ".zgroup", cancellationToken)
            .ConfigureAwait(false);
        var rootAttrsIdentity = await TryReadObjectIdentityAsync(context, ".zattrs", cancellationToken)
            .ConfigureAwait(false);

        var entries = new List<(string Segment, string Version)>();
        AddIfVersioned(entries, ".zgroup", groupIdentity);
        AddIfVersioned(entries, ".zattrs", rootAttrsIdentity);

        var discoveredPaths = rootAttrsIdentity.Found
            ? await DiscoverV2ArrayPathsAsync(context, cancellationToken).ConfigureAwait(false)
            : [];

        var hasRootArray = await CollectArrayIdentitiesAsync(context, (discoveredPaths, entries), cancellationToken)
            .ConfigureAwait(false);

        if ((!groupIdentity.Found && !hasRootArray) || entries.Count == 0)
        {
            return null;
        }

        var prefix = groupIdentity.Found ? ".zgroup" : ".zarray";
        var payload = string.Join('\n', entries.Select(static entry => entry.Segment + "=" + entry.Version));
        return prefix + "#" + Digest(payload);
    }

    private static async Task<bool> CollectArrayIdentitiesAsync(
        StoreReadContext context,
        (IReadOnlyList<string> Paths, List<(string Segment, string Version)> Entries) target,
        CancellationToken cancellationToken)
    {
        if (target.Paths.Count == 0)
        {
            var rootArray = await TryReadObjectIdentityAsync(context, ".zarray", cancellationToken)
                .ConfigureAwait(false);
            AddIfVersioned(target.Entries, ".zarray", rootArray);
            return rootArray.Found;
        }

        foreach (var path in target.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var zarraySegment = path + "/.zarray";
            var zattrsSegment = path + "/.zattrs";
            AddIfVersioned(
                target.Entries,
                zarraySegment,
                await TryReadObjectIdentityAsync(context, zarraySegment, cancellationToken).ConfigureAwait(false));
            AddIfVersioned(
                target.Entries,
                zattrsSegment,
                await TryReadObjectIdentityAsync(context, zattrsSegment, cancellationToken).ConfigureAwait(false));
        }

        return false;
    }

    private static async Task<string[]> DiscoverV2ArrayPathsAsync(
        StoreReadContext context,
        CancellationToken cancellationToken)
    {
        using var attrsDoc = await TryReadAttrsDocumentAsync(context, ".zattrs", cancellationToken)
            .ConfigureAwait(false);
        if (attrsDoc is null || attrsDoc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        AddVariableNames(attrsDoc.RootElement, prefix: null, paths);
        await AddMultiscaleAssetPathsAsync(context, (attrsDoc.RootElement, paths), cancellationToken)
            .ConfigureAwait(false);
        return [.. paths];
    }

    private static async Task AddMultiscaleAssetPathsAsync(
        StoreReadContext context,
        (JsonElement RootAttrs, SortedSet<string> Paths) target,
        CancellationToken cancellationToken)
    {
        if (FindMultiscaleLayout(target.RootAttrs) is not { } layout)
        {
            return;
        }

        foreach (var item in layout.EnumerateArray())
        {
            if (TryReadSafeAssetName(item) is not { } asset)
            {
                continue;
            }

            AddDiscoveredPath(target.Paths, asset);
            await AddChildGroupVariablesAsync(context, (asset, target.Paths), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AddChildGroupVariablesAsync(
        StoreReadContext context,
        (string Asset, SortedSet<string> Paths) target,
        CancellationToken cancellationToken)
    {
        using var childAttrs = await TryReadAttrsDocumentAsync(context, target.Asset + "/.zattrs", cancellationToken)
            .ConfigureAwait(false);
        if (childAttrs is { RootElement.ValueKind: JsonValueKind.Object })
        {
            AddVariableNames(childAttrs.RootElement, target.Asset, target.Paths);
        }
    }

    private static JsonElement? FindMultiscaleLayout(JsonElement rootAttrs)
        => rootAttrs.TryGetProperty("multiscales", out var multiscales)
            && multiscales.ValueKind == JsonValueKind.Object
            && multiscales.TryGetProperty("layout", out var layout)
            && layout.ValueKind == JsonValueKind.Array
            ? layout
            : null;

    private static string? TryReadSafeAssetName(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("asset", out var assetEl)
            || assetEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var asset = assetEl.GetString()?.Trim().Trim('/');
        return string.IsNullOrWhiteSpace(asset) || ZarrMetadataExtractor.ContainsUnsafeSegment(asset)
            ? null
            : asset;
    }

    private static void AddVariableNames(JsonElement attrs, string? prefix, SortedSet<string> paths)
    {
        if (!attrs.TryGetProperty("variables", out var variables) || variables.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in variables.EnumerateArray())
        {
            if (TryReadSafeVariableName(entry) is { } name)
            {
                AddDiscoveredPath(paths, prefix is null ? name : prefix + "/" + name);
            }
        }
    }

    private static void AddDiscoveredPath(SortedSet<string> paths, string path)
    {
        if (!paths.Contains(path) && paths.Count >= MaxDiscoveredPaths)
        {
            throw new InvalidDataException($"Unconsolidated Zarr v2 store exposes more than {MaxDiscoveredPaths} paths.");
        }

        paths.Add(path);
    }

    private static string? TryReadSafeVariableName(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var name = entry.GetString()?.Trim().Trim('/');
        return string.IsNullOrWhiteSpace(name) || ZarrMetadataExtractor.ContainsUnsafeSegment(name)
            ? null
            : name;
    }

    private static async Task<JsonDocument?> TryReadAttrsDocumentAsync(
        StoreReadContext context,
        string segment,
        CancellationToken cancellationToken)
    {
        try
        {
            var key = ZarrMetadataExtractor.JoinKey(context.Root.RootPath, segment);
            return await ZarrMetadataExtractor
                .TryReadJsonDocumentAsync(context.Reader, context.Root.Bucket, key, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void AddIfVersioned(
        List<(string Segment, string Version)> entries,
        string segment,
        (bool Found, string? Version) identity)
    {
        if (identity.Found && identity.Version is not null)
        {
            entries.Add((segment, identity.Version));
        }
    }

    private static async Task<(bool Found, string? Version)> TryReadObjectIdentityAsync(
        StoreReadContext context,
        string segment,
        CancellationToken cancellationToken)
    {
        var key = ZarrMetadataExtractor.JoinKey(context.Root.RootPath, segment);
        try
        {
            var metadata = await context.Reader
                .GetObjectMetadataAsync(context.Root.Bucket, key, cancellationToken)
                .ConfigureAwait(false);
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
