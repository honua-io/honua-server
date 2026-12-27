// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

public static class SceneQuadtreePartitioner
{
    public static SceneTileTree Partition(
        IReadOnlyList<SceneFeature> features,
        double[] boundsDegrees,
        double rootGeometricError,
        SceneLodOptions options)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(boundsDegrees);
        ArgumentNullException.ThrowIfNull(options);
        if (boundsDegrees.Length != 4)
        {
            throw new ArgumentException("boundsDegrees must have exactly 4 elements.", nameof(boundsDegrees));
        }
        if (features.Count == 0)
        {
            throw new ArgumentException("At least one feature is required to partition.", nameof(features));
        }

        // Index features by their assigned leaf path during recursion. We carry
        // the original index so feature ordering inside any node is a stable
        // ascending sequence (preserving the caller's primary-key order).
        var indices = new int[features.Count];
        for (var i = 0; i < features.Count; i++)
        {
            indices[i] = i;
        }

        var centroids = new (double Lon, double Lat)[features.Count];
        for (var i = 0; i < features.Count; i++)
        {
            centroids[i] = ComputeCentroid(features[i].Geometry.Vertices);
        }

        var root = BuildNode(
            features,
            centroids,
            indices,
            west: boundsDegrees[0],
            south: boundsDegrees[1],
            east: boundsDegrees[2],
            north: boundsDegrees[3],
            depth: 0,
            geometricError: rootGeometricError,
            options);

        return new SceneTileTree(root, rootGeometricError);
    }

    private static SceneTileNode BuildNode(
        IReadOnlyList<SceneFeature> features,
        (double Lon, double Lat)[] centroids,
        int[] memberIndices,
        double west,
        double south,
        double east,
        double north,
        int depth,
        double geometricError,
        SceneLodOptions options)
    {
        var leafThresholdReached = memberIndices.Length <= options.MaxFeaturesPerTile
            && FitsVertexLimit(memberIndices.Select(index => features[index]), options);
        var depthLimitReached = depth >= options.MaxDepth;

        var cell = new TileCell
        {
            Bounds = (west, south, east, north),
            Depth = depth,
            GeometricError = geometricError,
        };
        if (leafThresholdReached || depthLimitReached)
        {
            return BuildLeaf(features, memberIndices, cell);
        }

        // Interior node: split into four lon/lat quadrants about the envelope
        // midpoint. A feature is assigned to the quadrant containing its
        // centroid; midpoint ties bias toward the lower/left quadrant so the
        // assignment is total and deterministic.
        var midLon = (west + east) * 0.5;
        var midLat = (south + north) * 0.5;

        var sw = new List<int>();
        var se = new List<int>();
        var nw = new List<int>();
        var ne = new List<int>();

        foreach (var index in memberIndices)
        {
            var (lon, lat) = centroids[index];
            var isEast = lon > midLon;
            var isNorth = lat > midLat;
            if (isNorth)
            {
                (isEast ? ne : nw).Add(index);
            }
            else
            {
                (isEast ? se : sw).Add(index);
            }
        }

        // One quadrant holding everything means the bounds are far wider than the
        // members, as when one distant feature stretched them. Split the members'
        // own envelope instead, at the same depth. Bounds that already are that
        // envelope cannot separate the members, so they stay one leaf.
        var nonEmptyQuadrants =
            (sw.Count > 0 ? 1 : 0) +
            (se.Count > 0 ? 1 : 0) +
            (nw.Count > 0 ? 1 : 0) +
            (ne.Count > 0 ? 1 : 0);
        if (nonEmptyQuadrants <= 1)
        {
            var envelope = CentroidEnvelope(centroids, memberIndices);
            if (envelope.Equals(cell.Bounds))
            {
                return BuildLeaf(features, memberIndices, cell);
            }

            var tightError = depth == 0
                ? geometricError
                : Math.Min(geometricError, ComputeEnvelopeGeometricError(features, memberIndices, envelope));
            return BuildNode(
                features,
                centroids,
                memberIndices,
                envelope.West, envelope.South, envelope.East, envelope.North,
                depth,
                tightError,
                options);
        }

        var childError = geometricError * 0.5;
        var children = new List<SceneTileNode>(4);

        // Children are emitted in a fixed quadrant order (SW, SE, NW, NE) so the
        // tileset tree shape and content uris are deterministic.
        AddChild(children, features, centroids, sw, west, south, midLon, midLat, depth + 1, childError, options);
        AddChild(children, features, centroids, se, midLon, south, east, midLat, depth + 1, childError, options);
        AddChild(children, features, centroids, nw, west, midLat, midLon, north, depth + 1, childError, options);
        AddChild(children, features, centroids, ne, midLon, midLat, east, north, depth + 1, childError, options);

        // The interior node itself carries a thinned representative sample as a
        // coarse LOD (REPLACE refinement). Sampling strides the member set so
        // the sample is deterministic and spatially spread.
        var sample = SampleWithinVertexLimit(features, memberIndices, options);

        var nodeWest = west;
        var nodeSouth = south;
        var nodeEast = east;
        var nodeNorth = north;
        ExpandBoundsToFeatures(sample, ref nodeWest, ref nodeSouth, ref nodeEast, ref nodeNorth);
        ExpandBoundsToChildren(children, ref nodeWest, ref nodeSouth, ref nodeEast, ref nodeNorth);

        return new SceneTileNode(
            nodeWest, nodeSouth, nodeEast, nodeNorth,
            geometricError,
            depth,
            sample,
            children);
    }

    private readonly record struct TileCell
    {
        public required (double West, double South, double East, double North) Bounds { get; init; }

        public required int Depth { get; init; }

        public required double GeometricError { get; init; }
    }

    // A leaf carries every member feature in ascending original order.
    private static SceneTileNode BuildLeaf(
        IReadOnlyList<SceneFeature> features,
        int[] memberIndices,
        TileCell cell)
    {
        var leafFeatures = MaterializeFeatures(features, memberIndices);
        var (west, south, east, north) = cell.Bounds;
        ExpandBoundsToFeatures(leafFeatures, ref west, ref south, ref east, ref north);
        return new SceneTileNode(
            west, south, east, north,
            geometricError: LeafGeometricError(cell.Depth, cell.GeometricError),
            cell.Depth,
            leafFeatures,
            children: Array.Empty<SceneTileNode>());
    }

    private static (double West, double South, double East, double North) CentroidEnvelope(
        (double Lon, double Lat)[] centroids,
        int[] memberIndices)
    {
        var (west, south) = centroids[memberIndices[0]];
        var (east, north) = (west, south);
        foreach (var index in memberIndices)
        {
            var (lon, lat) = centroids[index];
            west = Math.Min(west, lon);
            south = Math.Min(south, lat);
            east = Math.Max(east, lon);
            north = Math.Max(north, lat);
        }

        return (west, south, east, north);
    }

    private static double ComputeEnvelopeGeometricError(
        IReadOnlyList<SceneFeature> features,
        int[] memberIndices,
        (double West, double South, double East, double North) envelope)
    {
        var minHeight = double.PositiveInfinity;
        var maxHeight = double.NegativeInfinity;
        foreach (var index in memberIndices)
        {
            foreach (var vertex in features[index].Geometry.Vertices)
            {
                var height = vertex.Height ?? 0d;
                if (height < minHeight) minHeight = height;
                if (height > maxHeight) maxHeight = height;
            }
        }

        if (!double.IsFinite(minHeight) || !double.IsFinite(maxHeight))
        {
            minHeight = 0d;
            maxHeight = 0d;
        }

        return GeodesicError.RootGeometricError(
            envelope.West, envelope.South, envelope.East, envelope.North, minHeight, maxHeight);
    }

    private static void ExpandBoundsToFeatures(
        SceneFeature[] features,
        ref double west,
        ref double south,
        ref double east,
        ref double north)
    {
        for (var i = 0; i < features.Length; i++)
        {
            var vertices = features[i].Geometry.Vertices;
            for (var v = 0; v < vertices.Count; v++)
            {
                var vertex = vertices[v];
                if (vertex.Longitude < west) west = vertex.Longitude;
                if (vertex.Latitude < south) south = vertex.Latitude;
                if (vertex.Longitude > east) east = vertex.Longitude;
                if (vertex.Latitude > north) north = vertex.Latitude;
            }
        }
    }

    private static void ExpandBoundsToChildren(
        List<SceneTileNode> children,
        ref double west,
        ref double south,
        ref double east,
        ref double north)
    {
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.West < west) west = child.West;
            if (child.South < south) south = child.South;
            if (child.East > east) east = child.East;
            if (child.North > north) north = child.North;
        }
    }

    private static double LeafGeometricError(int depth, double inheritedGeometricError)
        => depth == 0 ? inheritedGeometricError : 0.0;

    private static void AddChild(
        List<SceneTileNode> children,
        IReadOnlyList<SceneFeature> features,
        (double Lon, double Lat)[] centroids,
        List<int> members,
        double west,
        double south,
        double east,
        double north,
        int depth,
        double geometricError,
        SceneLodOptions options)
    {
        if (members.Count == 0)
        {
            return;
        }

        children.Add(BuildNode(
            features,
            centroids,
            members.ToArray(),
            west, south, east, north,
            depth,
            geometricError,
            options));
    }

    private static SceneFeature[] MaterializeFeatures(
        IReadOnlyList<SceneFeature> features,
        int[] memberIndices)
    {
        // memberIndices preserves ascending original order by construction
        // (recursion partitions an already-ascending slice into ascending
        // sub-slices), so no sort is needed.
        var result = new SceneFeature[memberIndices.Length];
        for (var i = 0; i < memberIndices.Length; i++)
        {
            result[i] = features[memberIndices[i]];
        }
        return result;
    }

    private static bool FitsVertexLimit(IEnumerable<SceneFeature> features, SceneLodOptions options)
        => options.MaxVerticesPerTile == long.MaxValue
            || features.Sum(feature => SceneOutputProjection.VertexCount(feature, options.Extrusion)) <= options.MaxVerticesPerTile;

    private static SceneFeature[] SampleWithinVertexLimit(
        IReadOnlyList<SceneFeature> features,
        int[] memberIndices,
        SceneLodOptions options)
    {
        var sample = SampleFeatures(features, memberIndices, options.InteriorSampleCount);
        while (!FitsVertexLimit(sample, options))
        {
            sample = SampleFeatures(features, memberIndices, sample.Length / 2);
        }

        return sample;
    }

    private static SceneFeature[] SampleFeatures(
        IReadOnlyList<SceneFeature> features,
        int[] memberIndices,
        int sampleCount)
    {
        // A non-positive sample count disables interior content entirely: the
        // interior node carries no features (and is therefore skipped by content
        // emission), so the tileset only carries leaf geometry. This honours the
        // documented SceneLodOptions.InteriorSampleCount contract ("Zero disables
        // interior content"). It is distinct from the case where the member set is
        // already at-or-below the cap, where the full set IS the representative
        // sample.
        if (sampleCount <= 0)
        {
            return Array.Empty<SceneFeature>();
        }

        if (memberIndices.Length <= sampleCount)
        {
            return MaterializeFeatures(features, memberIndices);
        }

        // Deterministic uniform stride over the ascending member set. Using a
        // fixed-point accumulator avoids floating-point drift and yields a
        // spatially spread, primary-key-ordered representative subset.
        var sample = new SceneFeature[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var sourceIndex = (int)((long)i * memberIndices.Length / sampleCount);
            sample[i] = features[memberIndices[sourceIndex]];
        }
        return sample;
    }

    private static (double Lon, double Lat) ComputeCentroid(IReadOnlyList<SceneVertex> vertices)
    {
        if (vertices.Count == 0)
        {
            return (0.0, 0.0);
        }
        if (vertices.Count == 1)
        {
            return (vertices[0].Longitude, vertices[0].Latitude);
        }

        // Arithmetic mean of the ring/line vertices. For a closed ring whose
        // first and last vertex coincide we drop the duplicate so the centroid
        // is not biased toward the closing vertex.
        var count = vertices.Count;
        var first = vertices[0];
        var last = vertices[count - 1];
        if (count > 2
            && SceneVertexCoordinates.DegreesEqual(first.Longitude, last.Longitude)
            && SceneVertexCoordinates.DegreesEqual(first.Latitude, last.Latitude))
        {
            count--;
        }

        var sumLon = 0.0;
        var sumLat = 0.0;
        for (var i = 0; i < count; i++)
        {
            sumLon += vertices[i].Longitude;
            sumLat += vertices[i].Latitude;
        }
        return (sumLon / count, sumLat / count);
    }
}
