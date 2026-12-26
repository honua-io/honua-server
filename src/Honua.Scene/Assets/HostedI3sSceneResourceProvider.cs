// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Microsoft.Extensions.Logging;

namespace Honua.Scene.Assets;

internal sealed partial class HostedI3sSceneResourceProvider(
    TimeProvider timeProvider,
    ILogger<HostedI3sSceneResourceProvider> logger) : II3sSceneResourceProvider, IDisposable
{
    private const string UnreadableReason = "Its published files could not be read. The server log has the cause.";
    // 3D Tiles SSE = geometricError * focalLength / distance. At 16 pixels,
    // the enclosing sphere projects to pi * (radius * 16 / error)^2 pixels².
    private const double ServingScreenSpaceError = 16;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, ResourceFlight> _flights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public async Task<I3sSceneAvailability> GetResourcesAsync(SceneDataset scene, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = scene.AssetRoot + "\n" + scene.TilesetFileName;
        var policy = scene.CachePolicy ?? SceneCachePolicy.Default;
        if (TryGetCurrent(scene, key, policy) is { } cached) { return I3sSceneAvailability.Available(cached); }
        ResourceFlight flight;
        lock (_cacheGate)
        {
            if (!_flights.TryGetValue(key, out flight!))
            {
                flight = new ResourceFlight();
                _flights.Add(key, flight);
            }
            flight.Users++;
        }
        var acquired = false;
        try
        {
            await flight.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (TryGetCurrent(scene, key, policy) is { } current) { return I3sSceneAvailability.Available(current); }

            lock (_cacheGate) { _cache.Remove(key); }
            var builder = new ResourceBuilder(scene, cancellationToken);
            var resources = await builder.BuildAsync().ConfigureAwait(false);
            if (!policy.NoStore && policy.MaxAgeSeconds > 0 && resources.ByteSize <= I3sServingLimits.MaxSceneBytes)
            {
                var created = timeProvider.GetUtcNow();
                lock (_cacheGate)
                {
                    while (_cache.Count >= 16 || _cache.Values.Sum(entry => entry.Resources.ByteSize) + resources.ByteSize > I3sServingLimits.MaxSceneBytes)
                    {
                        var oldest = _cache.MinBy(entry => entry.Value.Created).Key;
                        _cache.Remove(oldest);
                    }
                    _cache[key] = new(created, resources);
                }
            }

            return I3sSceneAvailability.Available(resources);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or IndexOutOfRangeException)
        {
            // Malformed or unsupported source assets are unavailable as a whole;
            // descriptors must never advertise invented or partially decoded resources.
            // Only the reader's own refusals are written for clients; other messages can name server paths.
            if (exception is InvalidDataException)
            {
                Log.Refused(logger, scene.Id, exception.Message);
                return I3sSceneAvailability.Unavailable(exception.Message);
            }

            Log.Unreadable(logger, scene.Id, exception);
            return I3sSceneAvailability.Unavailable(UnreadableReason);
        }
        finally
        {
            if (acquired) { flight.Gate.Release(); }
            lock (_cacheGate)
            {
                if (--flight.Users == 0)
                {
                    _flights.Remove(key);
                    flight.Gate.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_cacheGate) { _cache.Clear(); }
    }

    private I3sSceneResources? TryGetCurrent(SceneDataset scene, string key, SceneCachePolicy policy)
    {
        if (policy.NoStore) { return null; }
        CacheEntry? existing;
        lock (_cacheGate) { _cache.TryGetValue(key, out existing); }
        try
        {
            return existing is not null
                && timeProvider.GetUtcNow() - existing.Created < TimeSpan.FromSeconds(policy.MaxAgeSeconds)
                && existing.Resources.Assets.All(asset => IsCurrent(scene, asset))
                ? existing.Resources : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { return null; }
    }

    private static partial class Log
    {
        // Every request for such a scene comes here, and the response already carries the reason.
        [LoggerMessage(EventId = 8468, Level = LogLevel.Debug, Message = "Scene {SceneId} cannot be served as I3S: {Reason}")]
        public static partial void Refused(ILogger logger, string sceneId, string reason);

        [LoggerMessage(EventId = 8467, Level = LogLevel.Warning, Message = "The files of scene {SceneId} could not be read for I3S.")]
        public static partial void Unreadable(ILogger logger, string sceneId, Exception exception);
    }

    private sealed class ResourceFlight
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private static bool IsCurrent(SceneDataset scene, I3sAssetIdentity identity)
    {
        var relative = Path.GetRelativePath(scene.AssetRoot, identity.Path).Replace(Path.DirectorySeparatorChar, '/');
        return SceneAssetResolver.TryResolve(scene, relative, out var asset, out _)
            && asset.File.Length == identity.Length && asset.File.LastWriteTimeUtc == identity.LastWriteUtc;
    }

    private sealed record CacheEntry(DateTimeOffset Created, I3sSceneResources Resources);

    internal static IReadOnlyDictionary<string, SceneTextureBinding> MergeCompatibleTextures(SceneDecodedMesh[] meshes)
    {
        if (meshes.Length == 0)
        {
            return new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal);
        }

        var baseline = meshes[0].Textures;
        for (var index = 1; index < meshes.Length; index++)
        {
            var candidate = meshes[index].Textures;
            if (candidate.Count != baseline.Count)
            {
                return new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal);
            }

            foreach (var (key, expected) in baseline)
            {
                if (!candidate.TryGetValue(key, out var actual)
                    || actual.TexCoord != expected.TexCoord
                    || !Nullable.Equals(actual.Factor, expected.Factor)
                    || !actual.Resource.Bytes.AsSpan().SequenceEqual(expected.Resource.Bytes))
                {
                    return new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal);
                }
            }
        }

        return baseline;
    }

    private sealed class ResourceBuilder(SceneDataset scene, CancellationToken cancellationToken)
    {
        private readonly List<Node> _nodes = [];
        private readonly List<I3sAssetIdentity> _assets = [];
        private readonly SceneJsonBudget _tilesetJson = new(cancellationToken);
        private readonly HashSet<string> _activeTilesets = new(StringComparer.Ordinal);
        private long _readBytes;
        private int _vertices;

        public async Task<I3sSceneResources> BuildAsync()
        {
            var rootBytes = await ReadAsync(scene.TilesetFileName).ConfigureAwait(false);
            using var document = _tilesetJson.Parse(rootBytes);
            var axis = ReadAxis(document.RootElement);
            var root = document.RootElement.GetProperty("root");
            Walk(root, SceneAffineTransform.Identity, DirectoryOf(scene.TilesetFileName), axis, null, 0, true);
            PruneEmptyNodes();
            var meshes = _nodes.Where(node => node.Mesh is not null).Select(node => node.Mesh!).ToArray();
            if (meshes.Length == 0) { throw new InvalidDataException("Tileset has no persisted mesh content."); }
            var features = meshes.SelectMany(mesh => mesh.Triangles.Select(triangle => mesh.Features[triangle.Feature]))
                .GroupBy(feature => feature.Id).Select(group =>
                {
                    var first = group.First();
                    if (group.Any(feature => feature.Attributes.Count != first.Attributes.Count
                        || feature.Attributes.Any(pair => !first.Attributes.TryGetValue(pair.Key, out var value) || !SameScalar(value, pair.Value))))
                    {
                        throw new InvalidDataException("Two features in different tiles have the same identifier; publish the layer's object id with the tiles.");
                    }

                    return first;
                }).OrderBy(feature => feature.Id).ToArray();
            var attributes = I3sPersistedResourceEncoder.BuildAttributes(meshes.SelectMany(mesh => mesh.Features).ToArray());
            var materials = new List<I3sMaterialDefinition>();
            var textures = new List<I3sTextureSetDefinition>();
            var resources = new Dictionary<int, I3sNodeResources>();
            for (var index = 0; index < _nodes.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = _nodes[index];
                var positions = DescendantPositions(node.BoundsSource ?? index).ToArray();
                node.Entry.Obb = I3sPersistedResourceEncoder.Bounds(positions);
                node.Entry.LodThreshold = ScreenThreshold(node);
                if (node.Mesh is not { } mesh) { continue; }
                var encoded = I3sPersistedResourceEncoder.Encode(mesh, node.Entry.Obb, attributes, cancellationToken);
                var definition = materials.Count;
                materials.Add(I3sPersistedResourceEncoder.Material(mesh, textures));
                node.Entry.Mesh = new()
                {
                    Geometry = new() { Definition = 0, Resource = index, VertexCount = encoded.Geometry.VertexCount, FeatureCount = encoded.Geometry.FeatureCount },
                    Attribute = new() { Resource = index },
                    Material = new() { Definition = definition, Resource = index },
                };
                resources.Add(index, encoded);
            }

            var all = meshes.SelectMany(mesh => mesh.Triangles.SelectMany(triangle => new[] { triangle.A.Position, triangle.B.Position, triangle.C.Position }))
                .Select(point => EcefCoordinateTransform.FromEcef(point.X, point.Y, point.Z)).ToArray();
            var pages = _nodes.Select(node => node.Entry).Chunk(I3sNodePageProjector.NodesPerPage)
                .Select(entries => new I3sNodePageDocument { Nodes = entries }).ToArray();
            var result = new I3sSceneResources(pages, resources, attributes, I3sPersistedResourceEncoder.BuildFields(attributes), materials, textures,
                I3sPersistedResourceEncoder.Statistics(features, attributes),
                ComputeGeographicExtent(all),
                _assets.ToArray());
            if (result.ByteSize > I3sServingLimits.MaxSceneBytes) { throw SceneBytesExceeded(); }
            if (!result.Assets.All(asset => IsCurrent(scene, asset)))
            {
                throw new InvalidDataException("The scene's files changed while they were read.");
            }

            if (resources.ContainsKey(0))
            {
                return result;
            }

            var remainingBytes = I3sServingLimits.MaxSceneBytes - result.ByteSize;
            // A legacy root geometry response has one mesh, with no LOD traversal.
            // Select the first available mesh on each branch to avoid overlaying replacement LODs.
            var rootMeshes = CollectCoarsestMeshes(0).ToArray();
            var rootFeatureIds = rootMeshes.SelectMany(mesh => mesh.Triangles.Select(triangle => mesh.Features[triangle.Feature].Id)).ToHashSet();
            var rootFeatures = features.Where(feature => rootFeatureIds.Contains(feature.Id)).ToArray();
            var rootGeometry = BuildRootCompositeGeometry(rootMeshes, rootFeatures, _nodes[0].Entry.Obb!, attributes, remainingBytes, cancellationToken);
            return result with { RootGeometry = rootGeometry };
        }

        private IEnumerable<SceneDecodedMesh> CollectCoarsestMeshes(int index)
        {
            var node = _nodes[index];
            if (node.Mesh is { } mesh)
            {
                yield return mesh;
                yield break;
            }

            foreach (var child in node.Entry.Children!)
            {
                foreach (var descendant in CollectCoarsestMeshes(child))
                {
                    yield return descendant;
                }
            }
        }

        private static SceneExtent ComputeGeographicExtent(IReadOnlyList<(double Longitude, double Latitude, double Height)> points)
        {
            var rawMinLon = points.Min(p => p.Longitude);
            var rawMaxLon = points.Max(p => p.Longitude);
            var minLon = rawMinLon;
            var maxLon = rawMaxLon;

            // If the points span >180° around the globe, check whether wrapping across ±180° is narrower.
            if (rawMaxLon - rawMinLon > 180d)
            {
                var minWrapped = points.Min(p => p.Longitude < 0d ? p.Longitude + 360d : p.Longitude);
                var maxWrapped = points.Max(p => p.Longitude < 0d ? p.Longitude + 360d : p.Longitude);
                if (maxWrapped - minWrapped < rawMaxLon - rawMinLon)
                {
                    minLon = minWrapped > 180d ? minWrapped - 360d : minWrapped;
                    maxLon = maxWrapped > 180d ? maxWrapped - 360d : maxWrapped;
                }
            }

            return new(
                minLon,
                points.Min(p => p.Latitude),
                maxLon,
                points.Max(p => p.Latitude),
                points.Min(p => p.Height),
                points.Max(p => p.Height));
        }

        private static I3sNodeGeometry? BuildRootCompositeGeometry(
            SceneDecodedMesh[] meshes,
            SceneCachedFeature[] features,
            I3sOrientedBoundingBox rootObb,
            IReadOnlyList<I3sAttributeStorageInfo> attributes,
            long remainingBytes,
            CancellationToken cancellationToken)
        {
            var triangleCount = meshes.Sum(mesh => mesh.Triangles.Count);
            var vertexCount = triangleCount * 3L;
            if (I3sPersistedResourceEncoder.UncompressedGeometrySize(vertexCount, features.Length) > remainingBytes)
            {
                return null;
            }

            var featureIndexById = new Dictionary<long, int>(features.Length);
            for (var i = 0; i < features.Length; i++)
            {
                featureIndexById[features[i].Id] = i;
            }

            var mergedTriangles = new List<SceneMeshTriangle>(triangleCount);
            foreach (var mesh in meshes)
            {
                foreach (var triangle in mesh.Triangles)
                {
                    var featureId = mesh.Features[triangle.Feature].Id;
                    var remappedFeatureIndex = featureIndexById[featureId];
                    mergedTriangles.Add(triangle with { Feature = remappedFeatureIndex });
                }
            }

            if (mergedTriangles.Count == 0)
            {
                return null;
            }

            // Preserve textures when all coarsest meshes share compatible bindings; the legacy
            // nodes/0 and nodes/root geometry alias merges vertices/UVs while nodepages/0 stays structural.
            var preservedTextures = MergeCompatibleTextures(meshes);
            var compositeMesh = new SceneDecodedMesh(
                mergedTriangles,
                features,
                meshes[0].Material,
                preservedTextures);
            var encoded = I3sPersistedResourceEncoder.Encode(compositeMesh, rootObb, attributes, cancellationToken);
            return encoded.Geometry;
        }

        private void Walk(JsonElement tile, double[] parentTransform, string directory, string? upAxis, int? parent, int depth, bool root = false, string inheritedRefine = "REPLACE")
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > 128) { throw new InvalidDataException("The tileset nests more than 128 levels deep."); }
            var transform = SceneAffineTransform.Multiply(parentTransform, SceneAffineTransform.Read(tile, "transform"));
            var error = tile.TryGetProperty("geometricError", out var encodedError) ? encodedError.GetDouble() : 0;
            if (!double.IsFinite(error) || error < 0) { throw new InvalidDataException("Invalid geometric error."); }
            var refine = tile.TryGetProperty("refine", out var encodedRefine) ? encodedRefine.GetString() : inheritedRefine;
            if (refine is not ("ADD" or "REPLACE")) { throw new InvalidDataException("Unsupported tileset refinement mode."); }
            var node = Add(parent, error, null);
            var descendantParent = node;
            var meshes = new List<SceneDecodedMesh>();
            var hasContent = tile.TryGetProperty("content", out var content);
            var hasContents = tile.TryGetProperty("contents", out var contents);
            if (hasContent && hasContents) { throw new InvalidDataException("Tile cannot contain both content and contents."); }
            if (hasContent) { ReadContent(content); }
            if (hasContents)
            {
                foreach (var entry in contents.EnumerateArray()) { ReadContent(entry); }
            }

            if (meshes.Count > 1 && refine == "REPLACE"
                && tile.TryGetProperty("children", out var refinementChildren) && refinementChildren.GetArrayLength() > 0)
            {
                throw new InvalidDataException("Multi-mesh replacement hierarchies require compatible baked LOD meshes.");
            }
            if (meshes.Count > 0)
            {
                if (!root && meshes.Count == 1 && refine == "REPLACE")
                {
                    _nodes[node].Mesh = meshes[0];
                }
                else
                {
                    // ADD content is a persistent sibling: descendants cannot
                    // replace it. It may become visible earlier than 3D Tiles
                    // SSE traversal, preserving additive content without loss.
                    var groups = meshes.Select(mesh => Add(node, error, mesh)).ToArray();
                    if (refine == "REPLACE")
                    {
                        descendantParent = groups[0];
                        foreach (var group in groups) { _nodes[group].BoundsSource = node; }
                    }
                }
            }

            if (tile.TryGetProperty("children", out var children))
            {
                foreach (var child in children.EnumerateArray()) { Walk(child, transform, directory, upAxis, descendantParent, depth + 1, inheritedRefine: refine); }
            }

            void ReadContent(JsonElement entry)
            {
                var uri = entry.TryGetProperty("uri", out var encodedUri) ? encodedUri.GetString() : entry.GetProperty("url").GetString();
                var path = Join(directory, uri ?? throw new InvalidDataException("Missing content URI."));
                var bytes = Read(path);
                if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (!_activeTilesets.Add(path)) { throw new InvalidDataException("Cyclic external tileset."); }
                    using var nested = _tilesetJson.Parse(bytes);
                    Walk(nested.RootElement.GetProperty("root"), transform, DirectoryOf(path), ReadAxis(nested.RootElement), node, depth + 1, inheritedRefine: refine);
                    _activeTilesets.Remove(path);
                }
                else
                {
                    var decoded = SceneGlbAssetReader.Read(bytes, transform, upAxis, relative => Read(Join(DirectoryOf(path), relative)), cancellationToken);
                    foreach (var mesh in decoded)
                    {
                        _vertices = checked(_vertices + mesh.Triangles.Count * 3);
                        if (_vertices > I3sServingLimits.MaxSceneVertices)
                        {
                            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                                $"Its tiles hold more than {I3sServingLimits.MaxSceneVertices:N0} triangle vertices."));
                        }

                    }

                    meshes.AddRange(decoded);
                }
            }
        }

        private int Add(int? parent, double threshold, SceneDecodedMesh? mesh)
        {
            if (_nodes.Count >= I3sServingLimits.MaxSceneNodes)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                    $"Its tileset holds more than {I3sServingLimits.MaxSceneNodes:N0} nodes."));
            }

            var index = _nodes.Count;
            _nodes.Add(new(new() { Index = index, ParentIndex = parent, Children = new List<int>() }, mesh, threshold));
            if (parent is { } parentIndex) { ((List<int>)_nodes[parentIndex].Entry.Children!).Add(index); }
            return index;
        }

        private IEnumerable<SceneCartesian> DescendantPositions(int index)
        {
            if (_nodes[index].Mesh is { } mesh)
            {
                foreach (var triangle in mesh.Triangles)
                {
                    yield return triangle.A.Position;
                    yield return triangle.B.Position;
                    yield return triangle.C.Position;
                }
            }

            foreach (var child in _nodes[index].Entry.Children!)
            {
                foreach (var position in DescendantPositions(child)) { yield return position; }
            }
        }

        private void PruneEmptyNodes()
        {
            var retained = new bool[_nodes.Count];
            for (var index = _nodes.Count - 1; index >= 0; index--)
            {
                retained[index] = _nodes[index].Mesh is not null || _nodes[index].Entry.Children!.Any(child => retained[child]);
            }

            var mapping = new Dictionary<int, int>();
            for (var index = 0; index < _nodes.Count; index++)
            {
                if (retained[index]) { mapping[index] = mapping.Count; }
            }

            var nodes = _nodes.Where((_, index) => retained[index]).ToArray();
            foreach (var node in nodes)
            {
                node.Entry.Index = mapping[node.Entry.Index];
                node.Entry.ParentIndex = node.Entry.ParentIndex is { } parent ? mapping[parent] : null;
                node.Entry.Children = node.Entry.Children!.Where(child => retained[child]).Select(child => mapping[child]).ToArray();
                node.BoundsSource = node.BoundsSource is { } bounds ? mapping[bounds] : null;
            }

            _nodes.Clear();
            _nodes.AddRange(nodes);
        }

        private async Task<byte[]> ReadAsync(string path)
        {
            var asset = Resolve(path);
            await using var stream = new FileStream(asset.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var bytes = Allocate(stream.Length);
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (stream.Length != bytes.Length) { throw new InvalidDataException("Source asset changed while reading."); }
            Record(asset, bytes.Length);
            return bytes;
        }

        private byte[] Read(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = Resolve(path);
            using var stream = new FileStream(asset.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = Allocate(stream.Length);
            stream.ReadExactly(bytes);
            if (stream.Length != bytes.Length) { throw new InvalidDataException("Source asset changed while reading."); }
            Record(asset, bytes.Length);
            return bytes;
        }

        private ResolvedSceneAsset Resolve(string path)
        {
            if (!SceneAssetResolver.TryResolve(scene, path, out var asset, out _)) { throw new InvalidDataException("A file its tileset names is missing."); }
            if (asset.File.Length > I3sServingLimits.MaxSceneBytes - _readBytes) { throw SceneBytesExceeded(); }
            return asset;
        }

        private byte[] Allocate(long length)
        {
            if (length < 0 || length > I3sServingLimits.MaxSceneBytes - _readBytes) { throw SceneBytesExceeded(); }
            return new byte[checked((int)length)];
        }

        private static InvalidDataException SceneBytesExceeded()
            => new(string.Create(CultureInfo.InvariantCulture, $"It needs more than {I3sServingLimits.MaxSceneMebibytes} MiB."));

        private void Record(ResolvedSceneAsset asset, int bytes)
        {
            _readBytes = checked(_readBytes + bytes);
            if (_readBytes > I3sServingLimits.MaxSceneBytes || bytes != asset.File.Length) { throw new InvalidDataException("Source asset changed while reading."); }
            _assets.Add(new(asset.File.FullName, asset.File.Length, asset.File.LastWriteTimeUtc));
        }

        private static string Join(string directory, string uri)
        {
            var request = new SceneContentPathRequest
            {
                BaseDirectory = directory,
                Uri = uri,
                Mode = SceneContentPathMode.StrictEncodedSegments,
            };
            return SceneContentPath.NormalizeRelativePath(request)
                ?? throw new InvalidDataException("Only safe relative scene content URI paths are supported.");
        }
        private static string DirectoryOf(string path) => Path.GetDirectoryName(path)?.Replace(Path.DirectorySeparatorChar, '/') ?? "";
        private static string? ReadAxis(JsonElement document) => document.TryGetProperty("asset", out var asset) && asset.TryGetProperty("gltfUpAxis", out var axis) ? axis.GetString() : null;
        private static bool SameScalar(object? left, object? right)
        {
            if (Equals(left, right)) { return true; }
            if (left is long && right is double || right is long && left is double)
            {
                var integer = left is long value ? value : (long)right!;
                var number = left is double value2 ? value2 : (double)right!;
                return double.IsFinite(number) && number >= long.MinValue && number < 9223372036854775808d
                    && number == Math.Truncate(number) && (long)number == integer;
            }

            return false;
        }
        private static double ScreenThreshold(Node node)
        {
            if (node.Mesh is null || node.Entry.Children!.Count == 0) { return 0; }
            // Zero source error already meets every finite SSE target. Its mesh
            // must remain selected rather than refining at a threshold of zero.
            if (node.Error == 0) { return double.MaxValue; }
            var radiusSquared = node.Entry.Obb!.HalfSize.Sum(value => value * value);
            var threshold = Math.PI * radiusSquared * ServingScreenSpaceError * ServingScreenSpaceError / (node.Error * node.Error);
            if (!double.IsFinite(threshold) || threshold <= 0) { throw new InvalidDataException("Invalid projected LOD threshold."); }
            return threshold;
        }

        private sealed class Node(I3sNodePageEntry entry, SceneDecodedMesh? mesh, double error)
        {
            public I3sNodePageEntry Entry { get; } = entry;
            public SceneDecodedMesh? Mesh { get; set; } = mesh;
            public double Error { get; } = error;
            public int? BoundsSource { get; set; }
        }
    }
}
