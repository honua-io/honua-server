// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Domain = Honua.Core.Features.Scene.Domain;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal sealed record SceneTileEntry(
    string NodeId,
    Domain.TileNode Node,
    int Lod,
    IReadOnlyList<string> ChildIds)
{
    public string? ContentUri { get; init; }
}

internal sealed record NestedTilesetLoadOptions(
    string RootTilesetUri,
    Func<string, CancellationToken, Task<Domain.TilesetDocument>> LoadAsync);

internal sealed class TileTransformNotSupportedException(string message) : Exception(message);

internal static class SceneTileCatalog
{
    internal const int MaxNestingDepth = 128;
    internal const int MaxNestedTilesetExpansions = 1_024;
    internal const int MaxCatalogEntries = 100_000;

    private const int Wgs84 = 4326;
    private const double RadiansToDegrees = 180d / Math.PI;
    private const int BoxComponentCount = 12;
    private const int SphereComponentCount = 4;
    private static readonly double[] _identityTransform = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private sealed record WalkPosition(int Lod, int Depth, string BaseDirectory);

    private readonly record struct NodeTarget(Domain.TileNode? Node, string NodeId, WalkPosition Position);

    private sealed class WalkState(
        List<SceneTileEntry> accumulator,
        HashSet<string> activeTilesets,
        CancellationToken cancellationToken)
    {
        public List<SceneTileEntry> Accumulator { get; } = accumulator;
        public HashSet<string> ActiveTilesets { get; } = activeTilesets;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public int NestedTilesetExpansions { get; private set; }

        public void RecordNestedExpansion()
        {
            if (++NestedTilesetExpansions > MaxNestedTilesetExpansions)
            {
                throw new InvalidDataException($"The tileset exceeds the maximum of {MaxNestedTilesetExpansions} nested tileset expansions.");
            }
        }
    }

    private static void AddEntriesWithCap(
        List<SceneTileEntry> accumulator,
        SceneTileEntry nodeEntry,
        List<SceneTileEntry> contentEntries)
    {
        if (accumulator.Count + 1 + contentEntries.Count > MaxCatalogEntries)
        {
            throw new InvalidDataException($"The tileset exceeds the maximum of {MaxCatalogEntries} catalog entries.");
        }

        accumulator.Add(nodeEntry);
        accumulator.AddRange(contentEntries);
    }

    private sealed record AsyncWalkContext(WalkState State, NestedTilesetLoadOptions Options);

    private enum NestedHandling
    {
        KeepReference,
        Expand,
    }

    private sealed record NodeParts(
        string? ContentUri,
        List<string> ChildIds,
        List<SceneTileEntry> ContentEntries)
    {
        public List<(string ChildId, string NestedUri)> PendingNested { get; init; } = [];
        public int InlineChildStartIndex { get; init; }
        public NestedHandling Nested { get; init; }
    }

    public static IReadOnlyList<SceneTileEntry> Build(Domain.TilesetDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var entries = new List<SceneTileEntry>();
        WalkSync(new NodeTarget(document.Root, "0", new WalkPosition(0, 0, string.Empty)), entries);
        return entries;
    }

    public static async Task<IReadOnlyList<SceneTileEntry>> BuildAsync(
        Domain.TilesetDocument document,
        NestedTilesetLoadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);

        var normalizedRoot = NormalizeRelativePath(options.RootTilesetUri);
        var activeTilesets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(normalizedRoot))
        {
            activeTilesets.Add(normalizedRoot);
        }

        var entries = new List<SceneTileEntry>();
        var context = new AsyncWalkContext(new WalkState(entries, activeTilesets, cancellationToken), options);
        var rootTarget = new NodeTarget(document.Root, "0", new WalkPosition(0, 0, GetParentDirectory(normalizedRoot)));
        await WalkAsync(rootTarget, context).ConfigureAwait(false);
        return entries;
    }

    internal static bool IsNestedTilesetUri(string? uri)
        => !string.IsNullOrEmpty(uri)
            && Path.GetExtension(uri).Equals(".json", StringComparison.OrdinalIgnoreCase);

    internal static string GetParentDirectory(string? relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? string.Empty : normalized[..lastSlash];
    }

    internal static string ResolveRelativeUri(string baseDirectory, string uri)
    {
        var normalizedUri = uri.Replace('\\', '/');
        if (Path.IsPathRooted(normalizedUri)
            || normalizedUri.StartsWith('/')
            || normalizedUri.Contains(':', StringComparison.Ordinal))
        {
            return normalizedUri;
        }

        return CollapseDotSegments(string.IsNullOrEmpty(baseDirectory) ? normalizedUri : $"{baseDirectory}/{normalizedUri}");
    }

    private static string NormalizeRelativePath(string? relativePath)
        => string.IsNullOrEmpty(relativePath)
            ? string.Empty
            : CollapseDotSegments(relativePath.Replace('\\', '/'));

    // A nested tileset names files next to its own directory with "..". A ".." that would leave the scene stays in the
    // path, and SceneAssetResolver refuses it.
    private static string CollapseDotSegments(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment == ".." && segments.Count > 0 && segments[^1] != "..")
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        return string.Join('/', segments);
    }

    private static void ValidateNode(Domain.TileNode node, NodeTarget target)
    {
        if (target.Position.Depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"The tileset nests more than {MaxNestingDepth} levels deep.");
        }

        if (node.Content is not null && node.Contents is not null)
        {
            throw new InvalidDataException("Tile cannot contain both content and contents.");
        }

        if (node.Transform is { } transform && !transform.AsSpan().SequenceEqual(_identityTransform))
        {
            throw new TileTransformNotSupportedException(
                $"Tile '{target.NodeId}' is positioned by a transform, which the gRPC tile service cannot send. Read this scene over HTTP.");
        }
    }

    private static string ResolveContentUri(NodeTarget target, string uri)
    {
        var resolved = ResolveRelativeUri(target.Position.BaseDirectory, uri);
        return resolved.Length > 0
            ? resolved
            : throw new InvalidDataException($"The content path '{uri}' of tile '{target.NodeId}' does not name a file.");
    }

    private static void AppendChildIds(Domain.TileNode node, string nodeId, List<string> childIds)
    {
        var children = node.Children;
        if (children is null)
        {
            return;
        }

        for (var i = 0; i < children.Count; i++)
        {
            childIds.Add($"{nodeId}-{i}");
        }
    }

    private static Domain.TileNode CopyNodeWithContent(Domain.TileNode source, string resolvedUri)
        => new()
        {
            BoundingVolume = source.BoundingVolume,
            GeometricError = source.GeometricError,
            Refine = source.Refine,
            Transform = source.Transform,
            Content = new Domain.TileContent { Uri = resolvedUri },
        };

    private static NodeParts CollectLocalNodeParts(NodeTarget target)
        => CollectNodeParts(target, NestedHandling.KeepReference);

    private static NodeParts CollectExpandableNodeParts(NodeTarget target)
        => CollectNodeParts(target, NestedHandling.Expand);

    private static NodeParts CollectNodeParts(NodeTarget target, NestedHandling nested)
    {
        var node = target.Node!;
        var parts = new NodeParts(null, new List<string>(node.Children?.Count ?? 0), [])
        {
            Nested = nested,
        };
        string? contentUri = null;

        if (node.Contents is { Count: > 0 } contents)
        {
            CollectContentsArray(target, contents, parts);
        }
        else if (!string.IsNullOrWhiteSpace(node.Content?.Uri))
        {
            contentUri = CollectSingleContent(target, parts);
        }

        var inlineStart = parts.ChildIds.Count;
        AppendChildIds(node, target.NodeId, parts.ChildIds);
        return parts with { ContentUri = contentUri, InlineChildStartIndex = inlineStart };
    }

    private static void CollectContentsArray(
        NodeTarget target,
        IReadOnlyList<Domain.TileContent> contents,
        NodeParts parts)
    {
        var node = target.Node!;
        for (var i = 0; i < contents.Count; i++)
        {
            var uri = contents[i]?.Uri;
            if (string.IsNullOrWhiteSpace(uri))
            {
                continue;
            }

            var resolvedUri = ResolveContentUri(target, uri);
            var syntheticId = $"{target.NodeId}-c{i}";
            parts.ChildIds.Add(syntheticId);
            if (parts.Nested == NestedHandling.Expand && IsNestedTilesetUri(resolvedUri))
            {
                parts.PendingNested.Add((syntheticId, resolvedUri));
                continue;
            }

            if (parts.ContentEntries.Count >= MaxCatalogEntries)
            {
                throw new InvalidDataException($"The tileset exceeds the maximum of {MaxCatalogEntries} catalog entries.");
            }

            parts.ContentEntries.Add(new SceneTileEntry(
                syntheticId,
                CopyNodeWithContent(node, resolvedUri),
                target.Position.Lod,
                [])
            {
                ContentUri = resolvedUri,
            });
        }
    }

    private static string? CollectSingleContent(NodeTarget target, NodeParts parts)
    {
        var resolvedUri = ResolveContentUri(target, target.Node!.Content!.Uri);
        if (parts.Nested == NestedHandling.Expand && IsNestedTilesetUri(resolvedUri))
        {
            var nestedId = $"{target.NodeId}-ext";
            parts.ChildIds.Add(nestedId);
            parts.PendingNested.Add((nestedId, resolvedUri));
            return null;
        }

        return resolvedUri;
    }

    private static void WalkSync(NodeTarget target, List<SceneTileEntry> accumulator)
    {
        if (target.Node is null)
        {
            return;
        }

        ValidateNode(target.Node, target);
        var parts = CollectLocalNodeParts(target);
        AddEntriesWithCap(
            accumulator,
            new SceneTileEntry(target.NodeId, target.Node, target.Position.Lod, parts.ChildIds)
            {
                ContentUri = parts.ContentUri,
            },
            parts.ContentEntries);

        var children = target.Node.Children;
        if (children is null)
        {
            return;
        }

        var childPos = new WalkPosition(target.Position.Lod + 1, target.Position.Depth + 1, target.Position.BaseDirectory);
        for (var i = 0; i < children.Count; i++)
        {
            WalkSync(new NodeTarget(children[i], parts.ChildIds[parts.InlineChildStartIndex + i], childPos), accumulator);
        }
    }

    private static async Task WalkAsync(NodeTarget target, AsyncWalkContext context)
    {
        if (target.Node is null)
        {
            return;
        }

        context.State.CancellationToken.ThrowIfCancellationRequested();
        ValidateNode(target.Node, target);

        var parts = CollectExpandableNodeParts(target);
        AddEntriesWithCap(
            context.State.Accumulator,
            new SceneTileEntry(target.NodeId, target.Node, target.Position.Lod, parts.ChildIds)
            {
                ContentUri = parts.ContentUri,
            },
            parts.ContentEntries);

        foreach (var (childId, nestedUri) in parts.PendingNested)
        {
            var nestedPos = new WalkPosition(target.Position.Lod, target.Position.Depth + 1, target.Position.BaseDirectory);
            await ExpandNestedTilesetAsync(nestedUri, new NodeTarget(null, childId, nestedPos), context).ConfigureAwait(false);
        }

        var children = target.Node.Children;
        if (children is null)
        {
            return;
        }

        var childPos = new WalkPosition(target.Position.Lod + 1, target.Position.Depth + 1, target.Position.BaseDirectory);
        for (var i = 0; i < children.Count; i++)
        {
            await WalkAsync(new NodeTarget(children[i], parts.ChildIds[parts.InlineChildStartIndex + i], childPos), context)
                .ConfigureAwait(false);
        }
    }

    private static async Task ExpandNestedTilesetAsync(string nestedUri, NodeTarget target, AsyncWalkContext context)
    {
        if (target.Position.Depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"The tileset nests more than {MaxNestingDepth} levels deep.");
        }

        var normalizedUri = NormalizeRelativePath(nestedUri);
        if (!context.State.ActiveTilesets.Add(normalizedUri))
        {
            throw new InvalidDataException($"Cyclic nested tileset '{nestedUri}'.");
        }

        try
        {
            context.State.RecordNestedExpansion();
            var nestedDocument = await context.Options.LoadAsync(normalizedUri, context.State.CancellationToken)
                .ConfigureAwait(false);
            var nextPos = new WalkPosition(target.Position.Lod, target.Position.Depth, GetParentDirectory(normalizedUri));
            await WalkAsync(new NodeTarget(nestedDocument.Root, target.NodeId, nextPos), context).ConfigureAwait(false);
        }
        finally
        {
            context.State.ActiveTilesets.Remove(normalizedUri);
        }
    }

    public static Proto.TileNode ToProtoNode(SceneTileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var protoNode = new Proto.TileNode
        {
            NodeId = entry.NodeId,
            GeometricError = entry.Node.GeometricError,
            Lod = entry.Lod,
        };
        protoNode.ChildNodeIds.AddRange(entry.ChildIds);

        var boundingVolume = ToBoundingVolume(entry.Node.BoundingVolume);
        if (boundingVolume is not null)
        {
            protoNode.BoundingVolume = boundingVolume;
        }

        return protoNode;
    }

    public static Proto.BoundingVolume? ToBoundingVolume(Domain.BoundingVolume? volume)
    {
        if (volume is null)
        {
            return null;
        }

        if (TryDecodeRegion(volume.Region, out var decoded) && decoded.HasHeight)
        {
            return ToRegionVolume(decoded);
        }

        if (volume.Box is { Length: BoxComponentCount } box)
        {
            var boxVolume = new Proto.BoxVolume();
            boxVolume.Components.AddRange(box);
            return new Proto.BoundingVolume { Box = boxVolume };
        }

        if (volume.Sphere is { Length: SphereComponentCount } sphere)
        {
            return new Proto.BoundingVolume
            {
                Sphere = new Proto.SphereVolume
                {
                    CenterX = sphere[0],
                    CenterY = sphere[1],
                    CenterZ = sphere[2],
                    Radius = sphere[3],
                },
            };
        }

        return null;
    }

    private static Proto.BoundingVolume ToRegionVolume(DecodedRegion decoded)
    {
        return new Proto.BoundingVolume
        {
            Region = new Proto.Extent3D
            {
                Extent = new Proto.Extent
                {
                    Xmin = decoded.West,
                    Ymin = decoded.South,
                    Xmax = decoded.East,
                    Ymax = decoded.North,
                    SpatialReference = new Proto.SpatialReference { Wkid = Wgs84, LatestWkid = Wgs84 },
                },
                MinHeight = decoded.MinHeight,
                MaxHeight = decoded.MaxHeight,
            },
        };
    }

    private readonly record struct DecodedRegion(
        double West,
        double South,
        double East,
        double North,
        bool HasHeight,
        double MinHeight,
        double MaxHeight);

    private static bool TryDecodeRegion(double[]? region, out DecodedRegion decoded)
    {
        if (region is null || region.Length < 4)
        {
            decoded = default;
            return false;
        }

        var hasHeight = region.Length >= 6;
        decoded = new DecodedRegion(
            West: region[0],
            South: region[1],
            East: region[2],
            North: region[3],
            HasHeight: hasHeight,
            MinHeight: hasHeight ? region[4] : 0d,
            MaxHeight: hasHeight ? region[5] : 0d);
        return true;
    }

    public static Proto.TileContentType ContentTypeFromUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return Proto.TileContentType.Unspecified;
        }

        return Path.GetExtension(uri).ToLowerInvariant() switch
        {
            ".glb" => Proto.TileContentType.Glb,
            ".b3dm" => Proto.TileContentType.B3Dm,
            ".i3dm" => Proto.TileContentType.I3Dm,
            ".pnts" => Proto.TileContentType.Pnts,
            _ => Proto.TileContentType.Unspecified,
        };
    }

    public static bool IntersectsExtent(Domain.TileNode node, Proto.Extent3D? requestExtent)
    {
        ArgumentNullException.ThrowIfNull(node);

        var filter = requestExtent?.Extent;
        if (filter is null)
        {
            return true;
        }

        if (!TryDecodeRegion(node.BoundingVolume?.Region, out var decoded))
        {
            return true;
        }

        return EnvelopesIntersect(
            decoded.West * RadiansToDegrees,
            decoded.South * RadiansToDegrees,
            decoded.East * RadiansToDegrees,
            decoded.North * RadiansToDegrees,
            filter.Xmin, filter.Ymin, filter.Xmax, filter.Ymax);
    }

    public static bool EnvelopesIntersect(
        double aXmin, double aYmin, double aXmax, double aYmax,
        double bXmin, double bYmin, double bXmax, double bYmax)
        => aXmin <= bXmax
            && aXmax >= bXmin
            && aYmin <= bYmax
            && aYmax >= bYmin;
}
