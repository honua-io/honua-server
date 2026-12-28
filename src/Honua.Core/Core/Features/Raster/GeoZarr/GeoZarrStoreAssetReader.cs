// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal sealed record GeoZarrReadContext
{
    public required ICloudRangeReader Reader { get; init; }

    public required string Bucket { get; init; }

    public required string NormalizedRoot { get; init; }

    public JsonElement? ConsolidatedMap { get; init; }

    public required ZarrFormatVersion Format { get; init; }
}

internal sealed record GeoZarrLoadedLevelAssets
{
    public required ZarrArrayMetadata[] Arrays { get; init; }

    public JsonElement? Attributes { get; init; }
}

internal static class GeoZarrStoreAssetReader
{
    private const int MaxVariablesPerLevel = 64;

    public static async Task<ZarrStoreMetadata> LoadV2GeoZarrAsync(
        GeoZarrReadContext context,
        (JsonElement? Group, JsonElement Attributes, JsonDocument? Consolidated) v2Root,
        CancellationToken cancellationToken)
    {
        var parsedGeoZarr = GeoZarrMetadataParser.Parse(v2Root.Attributes);
        var variables = ZarrMetadataExtractor.ResolveVariables(v2Root.Group, v2Root.Attributes, v2Root.Consolidated);
        List<ZarrArrayMetadata>? singleScaleArrays = null;
        if (parsedGeoZarr.Multiscales is null)
        {
            var readContext = new ZarrConsolidatedMetadataReader.V2ArrayReadContext
            {
                Reader = context.Reader,
                Bucket = context.Bucket,
                NormalizedRoot = context.NormalizedRoot,
                ConsolidatedMap = context.ConsolidatedMap,
            };
            singleScaleArrays = await ZarrConsolidatedMetadataReader
                .ReadV2ArraysAsync(readContext, variables, cancellationToken)
                .ConfigureAwait(false);
            ZarrMetadataExtractor.ValidateV2Contract(singleScaleArrays);
        }

        return await GeoZarrStoreLoader.HydrateAsync(
                new GeoZarrHydrationInput
                {
                    Context = context,
                    RootAttributes = v2Root.Attributes,
                    ParsedRoot = parsedGeoZarr,
                    SingleScaleArrays = singleScaleArrays,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<ZarrStoreMetadata> LoadV3GeoZarrAsync(
        GeoZarrReadContext context,
        (JsonElement Root, string NodeType, JsonElement StoreAttrs) node,
        CancellationToken cancellationToken)
    {
        var parsedGeoZarr = GeoZarrMetadataParser.Parse(node.StoreAttrs);
        var singleScaleArrays = parsedGeoZarr.Multiscales is null || string.Equals(node.NodeType, "array", StringComparison.Ordinal)
            ? await ReadV3SingleScaleArraysAsync(context, node, cancellationToken).ConfigureAwait(false)
            : null;

        return await GeoZarrStoreLoader.HydrateAsync(
                new GeoZarrHydrationInput
                {
                    Context = context,
                    RootAttributes = node.StoreAttrs,
                    ParsedRoot = parsedGeoZarr,
                    SingleScaleArrays = singleScaleArrays,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<List<ZarrArrayMetadata>> ReadV3SingleScaleArraysAsync(
        GeoZarrReadContext context,
        (JsonElement Root, string NodeType, JsonElement StoreAttrs) node,
        CancellationToken cancellationToken)
    {
        if (string.Equals(node.NodeType, "array", StringComparison.Ordinal))
        {
            var singleName = ZarrMetadataExtractor.ResolveSingleName(context.NormalizedRoot);
            return [ZarrMetadataExtractor.ReadV3Array(node.Root, singleName, relativePath: string.Empty)];
        }

        var variables = ZarrMetadataExtractor.ResolveV3Variables(node.StoreAttrs, context.ConsolidatedMap);
        if (variables.Count == 0)
        {
            throw new InvalidDataException("Zarr v3 group discovery without an attributes.variables manifest is not supported.");
        }

        var groupContext = new ZarrConsolidatedMetadataReader.V3GroupReadContext
        {
            Reader = context.Reader,
            Bucket = context.Bucket,
            NormalizedRoot = context.NormalizedRoot,
            ConsolidatedMap = context.ConsolidatedMap,
            ParseArray = ZarrMetadataExtractor.ReadV3Array,
        };
        return await ZarrConsolidatedMetadataReader
            .ReadV3GroupArraysAsync(groupContext, variables, cancellationToken)
            .ConfigureAwait(false);
    }

    public static Task<GeoZarrLoadedLevelAssets> ReadLevelAssetsAsync(
        GeoZarrReadContext context,
        string assetPath,
        CancellationToken cancellationToken)
        => context.Format == ZarrFormatVersion.V3
            ? ReadV3LevelAssetsAsync(context, assetPath, cancellationToken)
            : ReadV2LevelAssetsAsync(context, assetPath, cancellationToken);

    private static async Task<GeoZarrLoadedLevelAssets> ReadV2LevelAssetsAsync(
        GeoZarrReadContext context,
        string assetPath,
        CancellationToken cancellationToken)
    {
        var confinedPrefix = GeoZarrMultiscalesParser.ResolveConfinedKey(context.NormalizedRoot, assetPath);
        var zarrayEl = await TryReadV2ElementAsync(context, (assetPath + "/.zarray", confinedPrefix + "/.zarray"), cancellationToken)
            .ConfigureAwait(false);
        var zattrsEl = await TryReadV2ElementAsync(context, (assetPath + "/.zattrs", confinedPrefix + "/.zattrs"), cancellationToken)
            .ConfigureAwait(false);

        if (zarrayEl is { } arrayNode)
        {
            var array = ZarrConsolidatedMetadataReader.ParseV2Array(
                arrayNode, zattrsEl, new ZarrConsolidatedMetadataReader.V2ArrayTarget { RelativePath = assetPath, Name = assetPath });
            return new GeoZarrLoadedLevelAssets { Arrays = [array], Attributes = zattrsEl };
        }

        var zgroupEl = await TryReadV2ElementAsync(context, (assetPath + "/.zgroup", confinedPrefix + "/.zgroup"), cancellationToken)
            .ConfigureAwait(false);
        if (zgroupEl is null)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscale asset '{assetPath}' was not found as a Zarr v2 array or group.");
        }

        var arrays = await ReadV2GroupArraysAsync(context, (assetPath, zattrsEl), cancellationToken).ConfigureAwait(false);
        return new GeoZarrLoadedLevelAssets { Arrays = arrays, Attributes = zattrsEl };
    }

    private static async Task<ZarrArrayMetadata[]> ReadV2GroupArraysAsync(
        GeoZarrReadContext context,
        (string AssetPath, JsonElement? Attrs) group,
        CancellationToken cancellationToken)
    {
        var childVariables = DiscoverV2ChildVariables(group.AssetPath, group.Attrs, context.ConsolidatedMap);
        if (childVariables.Count == 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscale group '{group.AssetPath}' exposes no discoverable variable arrays.");
        }

        var arrays = new List<ZarrArrayMetadata>(childVariables.Count);
        foreach (var varName in childVariables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relPath = group.AssetPath + "/" + varName;
            var childPrefix = GeoZarrMultiscalesParser.ResolveConfinedKey(context.NormalizedRoot, relPath);
            var childArrayEl = await TryReadV2ElementAsync(context, (relPath + "/.zarray", childPrefix + "/.zarray"), cancellationToken)
                .ConfigureAwait(false);
            if (childArrayEl is not { } childNode)
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr multiscale variable '{relPath}' is missing .zarray metadata.");
            }

            var childAttrsEl = await TryReadV2ElementAsync(context, (relPath + "/.zattrs", childPrefix + "/.zattrs"), cancellationToken)
                .ConfigureAwait(false);
            arrays.Add(ZarrConsolidatedMetadataReader.ParseV2Array(
                childNode, childAttrsEl, new ZarrConsolidatedMetadataReader.V2ArrayTarget { RelativePath = relPath, Name = relPath }));
        }

        return [.. arrays];
    }

    private static async Task<GeoZarrLoadedLevelAssets> ReadV3LevelAssetsAsync(
        GeoZarrReadContext context,
        string assetPath,
        CancellationToken cancellationToken)
    {
        var node = await TryReadV3NodeAsync(context, assetPath, cancellationToken).ConfigureAwait(false);
        if (node is not { } root)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscale asset '{assetPath}' is missing zarr.json metadata.");
        }

        var nodeType = ZarrMetadataExtractor.ValidateV3Node(root, expectedNodeType: null, assetPath);
        JsonElement? attrs = root.TryGetProperty("attributes", out var attrsEl) && attrsEl.ValueKind == JsonValueKind.Object
            ? attrsEl
            : null;

        if (string.Equals(nodeType, "array", StringComparison.Ordinal))
        {
            var array = ZarrMetadataExtractor.ReadV3Array(root, assetPath, assetPath);
            return new GeoZarrLoadedLevelAssets { Arrays = [array], Attributes = attrs };
        }

        var arrays = await ReadV3GroupArraysAsync(context, (assetPath, attrs), cancellationToken).ConfigureAwait(false);
        return new GeoZarrLoadedLevelAssets { Arrays = arrays, Attributes = attrs };
    }

    private static async Task<ZarrArrayMetadata[]> ReadV3GroupArraysAsync(
        GeoZarrReadContext context,
        (string AssetPath, JsonElement? Attrs) group,
        CancellationToken cancellationToken)
    {
        var childVariables = DiscoverV3ChildVariables(group.AssetPath, group.Attrs, context.ConsolidatedMap);
        if (childVariables.Count == 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr v3 multiscale group '{group.AssetPath}' exposes no discoverable variable arrays.");
        }

        var arrays = new List<ZarrArrayMetadata>(childVariables.Count);
        foreach (var varName in childVariables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relPath = group.AssetPath + "/" + varName;
            var childNode = await TryReadV3NodeAsync(context, relPath, cancellationToken).ConfigureAwait(false);
            if (childNode is not { } childRoot)
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr v3 multiscale variable '{relPath}' is missing zarr.json metadata.");
            }

            arrays.Add(ZarrMetadataExtractor.ReadV3Array(childRoot, relPath, relPath));
        }

        return [.. arrays];
    }

    private static async Task<JsonElement?> TryReadV2ElementAsync(
        GeoZarrReadContext context,
        (string ConsolidatedKey, string StorageKey) keys,
        CancellationToken cancellationToken)
    {
        if (context.ConsolidatedMap is { ValueKind: JsonValueKind.Object } map
            && map.TryGetProperty(keys.ConsolidatedKey, out var entry)
            && entry.ValueKind == JsonValueKind.Object)
        {
            return entry.Clone();
        }

        using var doc = await ZarrMetadataExtractor
            .TryReadJsonDocumentAsync(context.Reader, context.Bucket, keys.StorageKey, cancellationToken)
            .ConfigureAwait(false);
        return doc?.RootElement.Clone();
    }

    private static async Task<JsonElement?> TryReadV3NodeAsync(
        GeoZarrReadContext context,
        string relativePath,
        CancellationToken cancellationToken)
    {
        if (context.ConsolidatedMap is { ValueKind: JsonValueKind.Object } map
            && map.TryGetProperty(relativePath, out var entry)
            && entry.ValueKind == JsonValueKind.Object)
        {
            return entry.Clone();
        }

        var confinedPrefix = GeoZarrMultiscalesParser.ResolveConfinedKey(context.NormalizedRoot, relativePath);
        using var doc = await ZarrMetadataExtractor
            .TryReadJsonDocumentAsync(context.Reader, context.Bucket, confinedPrefix + "/zarr.json", cancellationToken)
            .ConfigureAwait(false);
        return doc?.RootElement.Clone();
    }

    private static List<string> DiscoverV2ChildVariables(
        string assetPath,
        JsonElement? attrs,
        JsonElement? consolidatedMap)
    {
        var variables = ReadDeclaredVariables(attrs);
        if (variables.Count > 0 || consolidatedMap is not { ValueKind: JsonValueKind.Object } map)
        {
            return variables;
        }

        var prefix = assetPath + "/";
        const string suffix = "/.zarray";
        foreach (var property in map.EnumerateObject())
        {
            if (!property.Name.StartsWith(prefix, StringComparison.Ordinal)
                || !property.Name.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var candidate = property.Name[prefix.Length..^suffix.Length];
            AddBoundedChildVariable(variables, candidate);
        }

        return variables;
    }

    private static List<string> DiscoverV3ChildVariables(
        string assetPath,
        JsonElement? attrs,
        JsonElement? consolidatedMap)
    {
        var variables = ReadDeclaredVariables(attrs);
        if (variables.Count > 0 || consolidatedMap is not { ValueKind: JsonValueKind.Object } map)
        {
            return variables;
        }

        var prefix = assetPath + "/";
        foreach (var property in map.EnumerateObject())
        {
            if (!property.Name.StartsWith(prefix, StringComparison.Ordinal)
                || property.Value.ValueKind != JsonValueKind.Object
                || !property.Value.TryGetProperty("node_type", out var typeEl)
                || !string.Equals(typeEl.GetString(), "array", StringComparison.Ordinal))
            {
                continue;
            }

            var candidate = property.Name[prefix.Length..];
            AddBoundedChildVariable(variables, candidate);
        }

        return variables;
    }

    private static List<string> ReadDeclaredVariables(JsonElement? attrs)
    {
        var variables = new List<string>();
        if (attrs is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("variables", out var listEl)
            || listEl.ValueKind != JsonValueKind.Array)
        {
            return variables;
        }

        foreach (var item in listEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
            {
                AddBoundedChildVariable(variables, name);
            }
        }

        return variables;
    }

    private static void AddBoundedChildVariable(List<string> variables, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains('/'))
        {
            return;
        }

        GeoZarrMultiscalesParser.ValidateSafeAssetPath(candidate);
        if (variables.Count >= MaxVariablesPerLevel)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscale group exceeds {MaxVariablesPerLevel} variables.");
        }

        if (!variables.Contains(candidate, StringComparer.Ordinal))
        {
            variables.Add(candidate);
        }
    }
}
