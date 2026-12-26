// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.Triangulate.Polygon;

namespace Honua.Core.Features.Scene.Generation;

internal readonly record struct PolygonRingTarget
{
    public required SceneFeature Feature { get; init; }
    public required IReadOnlyList<SceneVertex> Ring { get; init; }
    public IReadOnlyList<IReadOnlyList<SceneVertex>>? InteriorRings { get; init; }
    public required float FeatureIndex { get; init; }
    public MetadataV2ExtrusionInfo? Extrusion { get; init; }
    public required List<double> Positions { get; init; }
    public required List<float> FeatureIds { get; init; }
}

internal static class ScenePolygonTriangulator
{
    private static readonly GeometryFactory Factory = new();

    public static void AppendPolygon(
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        var ringCount = TrimClosingDuplicateCount(target.Ring);
        if (ringCount < 3)
        {
            return;
        }

        var triangles = Triangulate(target.Ring, ringCount, target.InteriorRings);
        if (triangles.Count == 0)
        {
            return;
        }

        if (target.Extrusion is not { } extrusion)
        {
            AppendTriangles(triangles, heightOverride: null, target, appendVertex);
            return;
        }

        var topHeight = SceneExtrusionResolver.ResolveTopHeightMeters(target.Feature, extrusion);
        var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(target.Feature, extrusion);
        var topZ = baseHeight + topHeight;
        AppendTriangles(triangles, topZ, target, appendVertex);
        if (topHeight == 0)
        {
            return;
        }

        AppendBottomTriangles(triangles, baseHeight, target, appendVertex);
        AppendExtrusionWalls(new WallSpan(ringCount, baseHeight, topZ), target, appendVertex);
    }

    private readonly record struct WallSpan(int RingCount, double BaseHeight, double TopZ);

    private static void AppendTriangles(
        List<(SceneVertex A, SceneVertex B, SceneVertex C)> triangles,
        double? heightOverride,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        foreach (var (a, b, c) in triangles)
        {
            appendVertex(a, heightOverride, target);
            appendVertex(b, heightOverride, target);
            appendVertex(c, heightOverride, target);
        }
    }

    private static void AppendBottomTriangles(
        List<(SceneVertex A, SceneVertex B, SceneVertex C)> triangles,
        double baseHeight,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        foreach (var (a, b, c) in triangles)
        {
            appendVertex(a, baseHeight, target);
            appendVertex(c, baseHeight, target);
            appendVertex(b, baseHeight, target);
        }
    }

    private static void AppendExtrusionWalls(
        WallSpan span,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        AppendOuterWallRing(target.Ring, span, target, appendVertex);
        if (target.InteriorRings is not { Count: > 0 } holes)
        {
            return;
        }

        foreach (var hole in holes)
        {
            var holeCount = TrimClosingDuplicateCount(hole);
            if (holeCount >= 3)
            {
                AppendHoleWallRing(hole, span with { RingCount = holeCount }, target, appendVertex);
            }
        }
    }

    private static void AppendOuterWallRing(
        IReadOnlyList<SceneVertex> ring,
        WallSpan span,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        for (var i = 0; i < span.RingCount; i++)
        {
            AppendWallQuad(ring[i], ring[(i + 1) % span.RingCount], span, target, appendVertex);
        }
    }

    private static void AppendHoleWallRing(
        IReadOnlyList<SceneVertex> ring,
        WallSpan span,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        for (var i = 0; i < span.RingCount; i++)
        {
            AppendWallQuad(ring[(i + 1) % span.RingCount], ring[i], span, target, appendVertex);
        }
    }

    private static void AppendWallQuad(
        SceneVertex current,
        SceneVertex next,
        WallSpan span,
        PolygonRingTarget target,
        Action<SceneVertex, double?, PolygonRingTarget> appendVertex)
    {
        appendVertex(current, span.BaseHeight, target);
        appendVertex(next, span.BaseHeight, target);
        appendVertex(next, span.TopZ, target);

        appendVertex(current, span.BaseHeight, target);
        appendVertex(next, span.TopZ, target);
        appendVertex(current, span.TopZ, target);
    }

    private static int TrimClosingDuplicateCount(IReadOnlyList<SceneVertex> ring)
    {
        var count = ring.Count;
        return count >= 3 && SceneVertexCoordinates.IsRingClosingDuplicate(ring[0], ring[count - 1])
            ? count - 1
            : count;
    }

    private static LinearRing? BuildLinearRing(IReadOnlyList<SceneVertex> ring, int count)
    {
        if (count < 3)
        {
            return null;
        }

        var coords = new Coordinate[count + 1];
        for (var i = 0; i < count; i++)
        {
            coords[i] = new CoordinateZ(ring[i].Longitude, ring[i].Latitude, ring[i].Height ?? 0.0);
        }

        coords[count] = coords[0].Copy();
        try
        {
            return Factory.CreateLinearRing(coords);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static LinearRing[] BuildHoleRings(IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings)
    {
        if (interiorRings is not { Count: > 0 })
        {
            return [];
        }

        var holes = new List<LinearRing>(interiorRings.Count);
        foreach (var hole in interiorRings)
        {
            if (BuildLinearRing(hole, TrimClosingDuplicateCount(hole)) is { } linearRing)
            {
                holes.Add(linearRing);
            }
        }

        return holes.ToArray();
    }

    private static List<(SceneVertex A, SceneVertex B, SceneVertex C)> Triangulate(
        IReadOnlyList<SceneVertex> ring,
        int ringCount,
        IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings)
    {
        var triangles = TryTriangulateWithNts(ring, ringCount, interiorRings);
        if (triangles.Count > 0 || interiorRings is { Count: > 0 })
        {
            return triangles;
        }

        for (var i = 1; i < ringCount - 1; i++)
        {
            triangles.Add((ring[0], ring[i], ring[i + 1]));
        }

        return triangles;
    }

    private static List<(SceneVertex A, SceneVertex B, SceneVertex C)> TryTriangulateWithNts(
        IReadOnlyList<SceneVertex> ring,
        int ringCount,
        IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings)
    {
        var result = new List<(SceneVertex A, SceneVertex B, SceneVertex C)>();
        var shell = BuildLinearRing(ring, ringCount);
        if (shell is null)
        {
            return result;
        }

        try
        {
            var geometry = PolygonTriangulator.Triangulate(Factory.CreatePolygon(shell, BuildHoleRings(interiorRings)));
            for (var i = 0; i < geometry.NumGeometries; i++)
            {
                if (geometry.GetGeometryN(i) is Polygon tri && tri.ExteriorRing.Coordinates is { Length: >= 4 } c)
                {
                    result.Add((ToSceneVertex(c[0]), ToSceneVertex(c[1]), ToSceneVertex(c[2])));
                }
            }
        }
        catch (Exception ex) when (ex is TopologyException or ArgumentException)
        {
            result.Clear();
        }

        return result;
    }

    private static SceneVertex ToSceneVertex(Coordinate coordinate)
        => new(coordinate.X, coordinate.Y, double.IsNaN(coordinate.Z) ? null : coordinate.Z);
}
