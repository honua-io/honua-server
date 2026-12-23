// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Triangulate.Polygon;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.Scene.Conversion;

public static class I3sGeometryTranscoder
{
    public const int PositionBytesPerVertex = 12;

    public const int NormalBytesPerVertex = 12;

    public const int Uv0BytesPerVertex = 8;

    public const int ColorBytesPerVertex = 4;

    public const int VertexStrideBytes =
        PositionBytesPerVertex + NormalBytesPerVertex + Uv0BytesPerVertex + ColorBytesPerVertex;

    public const int HeaderBytes = 8;

    public const int FeatureIdBytes = 8;

    public const int FaceRangeBytes = 8;

    public const int FeatureRecordBytes = FeatureIdBytes + FaceRangeBytes;

    private const byte OpaqueWhiteR = 255;
    private const byte OpaqueWhiteG = 255;
    private const byte OpaqueWhiteB = 255;
    private const byte OpaqueWhiteA = 255;

    public static I3sTranscodedGeometry Transcode(
        IReadOnlyList<SceneFeature> features,
        MetadataV2ExtrusionInfo? extrusion = null)
    {
        ArgumentNullException.ThrowIfNull(features);

        if (features.Count == 0)
        {
            throw new ArgumentException("At least one feature is required to transcode a node geometry.", nameof(features));
        }

        for (var i = 0; i < features.Count; i++)
        {
            if (features[i].Geometry.Kind != SceneGeometryKind.Polygon)
            {
                throw new ArgumentException(
                    "The I3S Default 3D Object geometry profile transcodes polygon/extruded features only; " +
                    $"feature at index {i} is '{features[i].Geometry.Kind}'.",
                    nameof(features));
            }
        }

        // 1. Accumulate triangle vertices in double-precision ECEF, tracking the
        //    per-feature vertex span so faceRange can name that feature's
        //    inclusive triangle indices.
        var positions = new List<double>(features.Count * 18);
        var featureRanges = new List<(long Id, int Start, int Count)>(features.Count);

        foreach (var feature in features)
        {
            var start = positions.Count / 3;
            AppendFeatureTriangles(feature, extrusion, positions);
            var count = positions.Count / 3 - start;
            // faceRange is an inclusive triangle pair (I3S geometryFaceRange).
            // A degenerate ring owns no faces, and an inclusive range cannot
            // represent an empty span, so those features are left out.
            if (count == 0)
            {
                continue;
            }

            if ((start % 3) != 0 || (count % 3) != 0)
            {
                throw new InvalidOperationException(
                    $"Feature {feature.Id} produced vertex span [{start}, {count}) " +
                    "which is not a whole number of triangles.");
            }

            featureRanges.Add((feature.Id, start, count));
        }

        var vertexCount = positions.Count / 3;
        if (vertexCount == 0)
        {
            throw new ArgumentException(
                $"No renderable triangle vertices produced for {features.Count} feature(s): all rings are degenerate " +
                "(fewer than 3 distinct vertices). Callers should drop such nodes before transcoding.",
                nameof(features));
        }

        // 2. Compute the node MBS centre (arithmetic mean of vertices) and radius
        //    (max distance from centre). Recentring about the MBS centre BEFORE
        //    the Float32 cast preserves precision (relative-to-centre).
        var (cx, cy, cz) = ComputeCentroid(positions, vertexCount);
        var radius = ComputeRadius(positions, cx, cy, cz);

        // 3. Per-triangle face normals (unit ECEF vectors) shared by the three
        //    vertices of each triangle. normalReferenceFrame = earth-centered.
        var normals = ComputeFaceNormals(positions);

        // 4. Pack contiguous attribute arrays + the feature id / faceRange arrays.
        var buffer = PackBuffer(positions, normals, featureRanges, vertexCount, cx, cy, cz);

        return new I3sTranscodedGeometry(buffer, [cx, cy, cz], radius, vertexCount, featureRanges.Count);
    }

    private static readonly GeometryFactory _geometryFactory = new();

    private readonly record struct PreparedRing(
        IReadOnlyList<SceneVertex> Vertices,
        Polygon Polygon,
        IPreparedGeometry Prepared)
    {
        public required double AbsArea { get; init; }
    }

    private readonly record struct ParsedRing(LinearRing Ring, double SignedArea);

    private readonly record struct PolygonPartGroup(
        IReadOnlyList<SceneVertex> Shell,
        IReadOnlyList<IReadOnlyList<SceneVertex>> Holes);

    private readonly record struct TranscodeContext(
        SceneFeature Feature,
        MetadataV2ExtrusionInfo? Extrusion,
        List<double> Positions);

    private readonly record struct FaceTarget(List<double> Positions, double? HeightOverride);

    private readonly record struct HeightSpan(double BaseHeight, double TopZ);

    private static void AppendFeatureTriangles(
        SceneFeature feature,
        MetadataV2ExtrusionInfo? extrusion,
        List<double> positions)
    {
        var context = new TranscodeContext(feature, extrusion, positions);
        if (feature.Geometry.Parts is { Count: > 0 } parts)
        {
            if (parts.Count == 1)
            {
                AppendPolygonGroupTriangles(context, new PolygonPartGroup(parts[0], []));
                return;
            }

            foreach (var group in GroupShellsAndHoles(parts))
            {
                AppendPolygonGroupTriangles(context, group);
            }

            return;
        }

        AppendPolygonGroupTriangles(context, new PolygonPartGroup(feature.Geometry.Vertices, []));
    }

    private static List<PolygonPartGroup> GroupShellsAndHoles(
        IReadOnlyList<IReadOnlyList<SceneVertex>> parts)
    {
        var rings = PrepareRings(parts);
        if (rings.Count == 0)
        {
            return [];
        }

        // Determine containment hierarchy by smallest enclosing ring and classify
        // shells vs holes by nesting parity so same-winding holes and islands work.
        var parent = AssignRingParents(rings);
        return BuildShellHoleGroups(rings, parent);
    }

    private static List<PreparedRing> PrepareRings(IReadOnlyList<IReadOnlyList<SceneVertex>> parts)
    {
        var rings = new List<PreparedRing>(parts.Count);
        foreach (var part in parts)
        {
            if (ParseLinearRing(part) is { } parsed)
            {
                var polygon = _geometryFactory.CreatePolygon(parsed.Ring);
                rings.Add(new PreparedRing(part, polygon, PreparedGeometryFactory.Prepare(polygon))
                {
                    AbsArea = Math.Abs(parsed.SignedArea)
                });
            }
        }

        return rings;
    }

    private static int[] AssignRingParents(List<PreparedRing> rings)
    {
        var parent = new int[rings.Count];
        for (var i = 0; i < rings.Count; i++)
        {
            parent[i] = FindSmallestEnclosingParent(rings, i);
        }

        return parent;
    }

    private static int FindSmallestEnclosingParent(List<PreparedRing> rings, int candidateIndex)
    {
        var candidate = rings[candidateIndex];
        var candidateEnvelope = candidate.Polygon.EnvelopeInternal;
        var bestParent = -1;
        var smallestArea = double.PositiveInfinity;
        for (var j = 0; j < rings.Count; j++)
        {
            if (candidateIndex == j)
            {
                continue;
            }

            var other = rings[j];
            var strictlyLarger = other.AbsArea > candidate.AbsArea
                || (other.AbsArea.CompareTo(candidate.AbsArea) == 0 && j < candidateIndex);
            if (strictlyLarger
                && other.AbsArea < smallestArea
                && other.Polygon.EnvelopeInternal.Covers(candidateEnvelope)
                && other.Prepared.Covers(candidate.Polygon))
            {
                bestParent = j;
                smallestArea = other.AbsArea;
            }
        }

        return bestParent;
    }

    private static List<PolygonPartGroup> BuildShellHoleGroups(List<PreparedRing> rings, int[] parent)
    {
        var shellHoles = new Dictionary<int, List<IReadOnlyList<SceneVertex>>>();
        for (var i = 0; i < rings.Count; i++)
        {
            var depth = 0;
            for (var p = parent[i]; p >= 0 && depth <= rings.Count; p = parent[p])
            {
                depth++;
            }

            if ((depth & 1) == 0)
            {
                shellHoles.TryAdd(i, []);
                continue;
            }

            var owner = parent[i];
            if (!shellHoles.TryGetValue(owner, out var holes))
            {
                holes = [];
                shellHoles[owner] = holes;
            }

            holes.Add(rings[i].Vertices);
        }

        var groups = new List<PolygonPartGroup>(shellHoles.Count);
        for (var i = 0; i < rings.Count; i++)
        {
            if (shellHoles.TryGetValue(i, out var holes))
            {
                groups.Add(new PolygonPartGroup(rings[i].Vertices, holes));
            }
        }

        return groups;
    }

    private static ParsedRing? ParseLinearRing(IReadOnlyList<SceneVertex> rawRing)
    {
        var ringCount = TrimClosingDuplicate(rawRing);
        if (ringCount < 3)
        {
            return null;
        }

        var coords = new Coordinate[ringCount + 1];
        for (var i = 0; i < ringCount; i++)
        {
            var v = rawRing[i];
            if (!double.IsFinite(v.Longitude) || !double.IsFinite(v.Latitude))
            {
                throw new ArgumentException("Scene polygon vertex contains a non-finite coordinate.");
            }

            coords[i] = new CoordinateZ(v.Longitude, v.Latitude, v.Height ?? 0.0);
        }

        coords[ringCount] = coords[0].Copy();
        var signedArea = ComputeSignedArea(rawRing, ringCount);
        return Math.Abs(signedArea) > 0d
            ? new ParsedRing(_geometryFactory.CreateLinearRing(coords), signedArea)
            : null;
    }

    private static double ComputeSignedArea(IReadOnlyList<SceneVertex> ring, int ringCount)
    {
        var origin = ring[0];
        var areaSum = 0d;
        for (var i = 0; i < ringCount; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ringCount];
            areaSum += ((a.Longitude - origin.Longitude) * (b.Latitude - origin.Latitude))
                - ((b.Longitude - origin.Longitude) * (a.Latitude - origin.Latitude));
        }

        return areaSum * 0.5d;
    }

    private static int TrimClosingDuplicate(IReadOnlyList<SceneVertex> ring)
    {
        var count = ring.Count;
        if (count >= 3 && SceneVertexCoordinates.IsRingClosingDuplicate(ring[0], ring[count - 1]))
        {
            count--;
        }

        return count;
    }

    private static void AppendPolygonGroupTriangles(TranscodeContext context, PolygonPartGroup group)
    {
        if (ParseLinearRing(group.Shell) is not { } shell)
        {
            return;
        }

        var holes = new List<LinearRing>(group.Holes.Count);
        var validHoleVertices = new List<IReadOnlyList<SceneVertex>>(group.Holes.Count);
        foreach (var holeRing in group.Holes)
        {
            if (ParseLinearRing(holeRing) is { } hole)
            {
                holes.Add(hole.Ring);
                validHoleVertices.Add(holeRing);
            }
        }

        var polygon = _geometryFactory.CreatePolygon(shell.Ring, [.. holes]);
        var triangles = PolygonTriangulator.Triangulate(polygon);
        if (context.Extrusion is null)
        {
            AppendUpwardTriangulatedFace(triangles, new FaceTarget(context.Positions, HeightOverride: null));
            return;
        }

        var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(context.Feature, context.Extrusion);
        var topZ = baseHeight + SceneExtrusionResolver.ResolveTopHeightMeters(context.Feature, context.Extrusion);
        var span = new HeightSpan(baseHeight, topZ);
        AppendUpwardTriangulatedFace(triangles, new FaceTarget(context.Positions, topZ));
        AppendDownwardTriangulatedFace(triangles, new FaceTarget(context.Positions, baseHeight));

        AppendOuterWallQuads(group.Shell, span, context.Positions);
        foreach (var holeVertices in validHoleVertices)
        {
            AppendHoleWallQuads(holeVertices, span, context.Positions);
        }
    }

    private readonly record struct TriangleVertices(Coordinate C0, Coordinate C1, Coordinate C2);

    private readonly record struct WallEdge(SceneVertex Current, SceneVertex Next);

    private static void AppendUpwardTriangulatedFace(NtsGeometry triangles, FaceTarget target)
    {
        for (var i = 0; i < triangles.NumGeometries; i++)
        {
            if (TryGetTriangleVertices(triangles.GetGeometryN(i)) is not { } tri)
            {
                continue;
            }

            var oriented = SignedCross(tri.C0, tri.C1, tri.C2) < 0d
                ? new TriangleVertices(tri.C0, tri.C2, tri.C1)
                : tri;
            AppendTriangle(oriented, target);
        }
    }

    private static void AppendDownwardTriangulatedFace(NtsGeometry triangles, FaceTarget target)
    {
        for (var i = 0; i < triangles.NumGeometries; i++)
        {
            if (TryGetTriangleVertices(triangles.GetGeometryN(i)) is not { } tri)
            {
                continue;
            }

            var oriented = SignedCross(tri.C0, tri.C1, tri.C2) > 0d
                ? new TriangleVertices(tri.C0, tri.C2, tri.C1)
                : tri;
            AppendTriangle(oriented, target);
        }
    }

    private static TriangleVertices? TryGetTriangleVertices(NtsGeometry geometry)
    {
        if (geometry is not Polygon triangle || triangle.ExteriorRing.Coordinates is not { Length: >= 4 } coords)
        {
            return null;
        }

        return new TriangleVertices(coords[0], coords[1], coords[2]);
    }

    private static double SignedCross(Coordinate c0, Coordinate c1, Coordinate c2)
        => ((c1.X - c0.X) * (c2.Y - c0.Y)) - ((c2.X - c0.X) * (c1.Y - c0.Y));

    private static void AppendTriangle(TriangleVertices tri, FaceTarget target)
    {
        AppendVertex(new SceneVertex(tri.C0.X, tri.C0.Y, double.IsNaN(tri.C0.Z) ? 0.0 : tri.C0.Z), target.HeightOverride, target.Positions);
        AppendVertex(new SceneVertex(tri.C1.X, tri.C1.Y, double.IsNaN(tri.C1.Z) ? 0.0 : tri.C1.Z), target.HeightOverride, target.Positions);
        AppendVertex(new SceneVertex(tri.C2.X, tri.C2.Y, double.IsNaN(tri.C2.Z) ? 0.0 : tri.C2.Z), target.HeightOverride, target.Positions);
    }

    // Outer shell walls walk CCW so (next - current) x up faces outward.
    private static void AppendOuterWallQuads(IReadOnlyList<SceneVertex> ring, HeightSpan span, List<double> positions)
    {
        var ringCount = TrimClosingDuplicate(ring);
        if (ringCount < 3)
        {
            return;
        }

        var reverse = ComputeSignedArea(ring, ringCount) < 0d;
        for (var i = 0; i < ringCount; i++)
        {
            var current = reverse ? ring[(ringCount - i) % ringCount] : ring[i];
            var next = reverse ? ring[ringCount - 1 - i] : ring[(i + 1) % ringCount];
            EmitWallQuad(new WallEdge(current, next), span, positions);
        }
    }

    // Hole walls walk CW so (next - current) x up faces into the hole.
    private static void AppendHoleWallQuads(IReadOnlyList<SceneVertex> ring, HeightSpan span, List<double> positions)
    {
        var ringCount = TrimClosingDuplicate(ring);
        if (ringCount < 3)
        {
            return;
        }

        var reverse = ComputeSignedArea(ring, ringCount) > 0d;
        for (var i = 0; i < ringCount; i++)
        {
            var current = reverse ? ring[(ringCount - i) % ringCount] : ring[i];
            var next = reverse ? ring[ringCount - 1 - i] : ring[(i + 1) % ringCount];
            EmitWallQuad(new WallEdge(current, next), span, positions);
        }
    }

    private static void EmitWallQuad(WallEdge edge, HeightSpan span, List<double> positions)
    {
        AppendVertex(edge.Current, span.BaseHeight, positions);
        AppendVertex(edge.Next, span.BaseHeight, positions);
        AppendVertex(edge.Next, span.TopZ, positions);

        AppendVertex(edge.Current, span.BaseHeight, positions);
        AppendVertex(edge.Next, span.TopZ, positions);
        AppendVertex(edge.Current, span.TopZ, positions);
    }

    private static void AppendVertex(SceneVertex vertex, double? heightOverride, List<double> positions)
    {
        var height = heightOverride ?? vertex.Height ?? 0.0;
        if (!double.IsFinite(vertex.Longitude) || !double.IsFinite(vertex.Latitude) || !double.IsFinite(height))
        {
            throw new ArgumentException("Feature vertices must have finite longitude, latitude, and height values.");
        }

        var (x, y, z) = EcefCoordinateTransform.ToEcef(vertex.Longitude, vertex.Latitude, height);
        positions.Add(x);
        positions.Add(y);
        positions.Add(z);
    }

    private static (double X, double Y, double Z) ComputeCentroid(List<double> positions, int vertexCount)
    {
        double cx = 0, cy = 0, cz = 0;
        for (var i = 0; i < positions.Count; i += 3)
        {
            cx += positions[i];
            cy += positions[i + 1];
            cz += positions[i + 2];
        }
        return (cx / vertexCount, cy / vertexCount, cz / vertexCount);
    }

    private static double ComputeRadius(List<double> positions, double cx, double cy, double cz)
    {
        var maxSq = 0.0;
        for (var i = 0; i < positions.Count; i += 3)
        {
            var dx = positions[i] - cx;
            var dy = positions[i + 1] - cy;
            var dz = positions[i + 2] - cz;
            var sq = (dx * dx) + (dy * dy) + (dz * dz);
            if (sq > maxSq)
            {
                maxSq = sq;
            }
        }
        return Math.Sqrt(maxSq);
    }

    private static float[] ComputeFaceNormals(List<double> positions)
    {
        var vertexCount = positions.Count / 3;
        var normals = new float[vertexCount * 3];
        for (var tri = 0; tri < vertexCount; tri += 3)
        {
            var i0 = tri * 3;
            var i1 = (tri + 1) * 3;
            var i2 = (tri + 2) * 3;

            var ax = positions[i1] - positions[i0];
            var ay = positions[i1 + 1] - positions[i0 + 1];
            var az = positions[i1 + 2] - positions[i0 + 2];
            var bx = positions[i2] - positions[i0];
            var by = positions[i2 + 1] - positions[i0 + 1];
            var bz = positions[i2 + 2] - positions[i0 + 2];

            var nx = (ay * bz) - (az * by);
            var ny = (az * bx) - (ax * bz);
            var nz = (ax * by) - (ay * bx);
            var length = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));

            if (!double.IsFinite(length) || length < 1e-12)
            {
                // Degenerate triangle: fall back to the outward radial direction
                // at the first vertex so the normal is a unit vector, not NaN.
                var px = positions[i0];
                var py = positions[i0 + 1];
                var pz = positions[i0 + 2];
                var plen = Math.Sqrt((px * px) + (py * py) + (pz * pz));
                if (plen < 1e-12)
                {
                    nx = 0; ny = 0; nz = 1; length = 1;
                }
                else
                {
                    nx = px; ny = py; nz = pz; length = plen;
                }
            }

            var fnx = (float)(nx / length);
            var fny = (float)(ny / length);
            var fnz = (float)(nz / length);

            for (var v = 0; v < 3; v++)
            {
                var o = (tri + v) * 3;
                normals[o] = fnx;
                normals[o + 1] = fny;
                normals[o + 2] = fnz;
            }
        }
        return normals;
    }

    private static byte[] PackBuffer(
        List<double> positions,
        float[] normals,
        List<(long Id, int Start, int Count)> featureRanges,
        int vertexCount,
        double cx,
        double cy,
        double cz)
    {
        var total = checked(HeaderBytes
            + (vertexCount * VertexStrideBytes)
            + (featureRanges.Count * FeatureRecordBytes));
        var buffer = new byte[total];
        var span = buffer.AsSpan();

        // Header: vertexCount, featureCount.
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], (uint)vertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)featureRanges.Count);

        // Contiguous vertex attributes, fixed I3S order: position, normal, uv0, color.
        var positionOffset = HeaderBytes;
        var normalOffset = positionOffset + (vertexCount * PositionBytesPerVertex);
        var uvOffset = normalOffset + (vertexCount * NormalBytesPerVertex);
        var colorOffset = uvOffset + (vertexCount * Uv0BytesPerVertex);
        for (var v = 0; v < vertexCount; v++)
        {
            var p = v * 3;
            var positionAt = positionOffset + (v * PositionBytesPerVertex);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(positionAt, 4), (float)(positions[p] - cx));
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(positionAt + 4, 4), (float)(positions[p + 1] - cy));
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(positionAt + 8, 4), (float)(positions[p + 2] - cz));

            var normalAt = normalOffset + (v * NormalBytesPerVertex);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(normalAt, 4), normals[p]);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(normalAt + 4, 4), normals[p + 1]);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(normalAt + 8, 4), normals[p + 2]);

            // uv0 placeholder (0,0): real unwrapping deferred.
            var uvAt = uvOffset + (v * Uv0BytesPerVertex);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(uvAt, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(uvAt + 4, 4), 0f);

            // color (opaque white): per-feature symbology baking deferred.
            var colorAt = colorOffset + (v * ColorBytesPerVertex);
            span[colorAt] = OpaqueWhiteR;
            span[colorAt + 1] = OpaqueWhiteG;
            span[colorAt + 2] = OpaqueWhiteB;
            span[colorAt + 3] = OpaqueWhiteA;
        }

        // Feature attributes, contiguous: every id, then every faceRange.
        // faceRange is the inclusive [first, last] triangle index
        // (vertexIndex = faceIndex * 3). See I3S geometryFaceRange.
        var featureIdOffset = colorOffset + (vertexCount * ColorBytesPerVertex);
        var faceRangeOffset = featureIdOffset + (featureRanges.Count * FeatureIdBytes);
        for (var i = 0; i < featureRanges.Count; i++)
        {
            var (id, start, count) = featureRanges[i];
            if (count <= 0 || (start % 3) != 0 || (count % 3) != 0)
            {
                throw new InvalidOperationException(
                    $"Feature {id} vertex span [{start}, {count}) is not a positive multiple of three vertices.");
            }

            if (id is < 0 or > int.MaxValue)
            {
                throw new InvalidOperationException(
                    $"Feature ID {id} is outside the supported I3S Oid32 range [0, {int.MaxValue}].");
            }

            BinaryPrimitives.WriteUInt64LittleEndian(
                span.Slice(featureIdOffset + (i * FeatureIdBytes), FeatureIdBytes),
                (ulong)id);

            var firstFace = (uint)(start / 3);
            var lastFace = (uint)((start + count) / 3 - 1);
            var faceAt = faceRangeOffset + (i * FaceRangeBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(faceAt, 4), firstFace);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(faceAt + 4, 4), lastFace);
        }

        return buffer;
    }
}
