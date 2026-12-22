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

    private static void AppendFeatureTriangles(
        SceneFeature feature,
        MetadataV2ExtrusionInfo? extrusion,
        List<double> positions)
    {
        if (feature.Geometry.Parts is { Count: > 0 } parts)
        {
            if (parts.Count == 1)
            {
                AppendPolygonGroupTriangles(feature, parts[0], [], extrusion, positions);
                return;
            }

            foreach (var (shell, holes) in GroupShellsAndHoles(parts))
            {
                AppendPolygonGroupTriangles(feature, shell, holes, extrusion, positions);
            }

            return;
        }

        AppendPolygonGroupTriangles(feature, feature.Geometry.Vertices, [], extrusion, positions);
    }

    private static List<(IReadOnlyList<SceneVertex> Shell, List<IReadOnlyList<SceneVertex>> Holes)> GroupShellsAndHoles(
        IReadOnlyList<IReadOnlyList<SceneVertex>> parts)
    {
        var validRings = new List<(IReadOnlyList<SceneVertex> Vertices, LinearRing Ring, double SignedArea, bool IsCcw)>();
        foreach (var part in parts)
        {
            if (TryCreateLinearRing(part, out var ring, out var signedArea))
            {
                validRings.Add((part, ring, signedArea, signedArea > 0d));
            }
        }

        if (validRings.Count == 0)
        {
            return [];
        }

        var majorityCcw = validRings.OrderByDescending(static r => Math.Abs(r.SignedArea)).First().IsCcw;
        var shells = new List<(IReadOnlyList<SceneVertex> Vertices, Polygon Polygon, IPreparedGeometry Prepared, double AbsArea, List<IReadOnlyList<SceneVertex>> Holes)>();
        var holes = new List<(IReadOnlyList<SceneVertex> Vertices, Polygon Polygon)>();

        foreach (var candidate in validRings)
        {
            var polygon = _geometryFactory.CreatePolygon(candidate.Ring);
            if (candidate.IsCcw == majorityCcw)
            {
                shells.Add((candidate.Vertices, polygon, PreparedGeometryFactory.Prepare(polygon), Math.Abs(candidate.SignedArea), []));
            }
            else
            {
                holes.Add((candidate.Vertices, polygon));
            }
        }

        if (shells.Count == 0)
        {
            return validRings.Select(static r => (r.Vertices, new List<IReadOnlyList<SceneVertex>>())).ToList();
        }

        foreach (var hole in holes)
        {
            var bestShellIndex = -1;
            var smallestArea = double.PositiveInfinity;
            var holeEnvelope = hole.Polygon.EnvelopeInternal;
            for (var i = 0; i < shells.Count; i++)
            {
                var shell = shells[i];
                if (shell.AbsArea < smallestArea
                    && shell.Polygon.EnvelopeInternal.Covers(holeEnvelope)
                    && shell.Prepared.Covers(hole.Polygon))
                {
                    bestShellIndex = i;
                    smallestArea = shell.AbsArea;
                }
            }

            if (bestShellIndex >= 0)
            {
                shells[bestShellIndex].Holes.Add(hole.Vertices);
            }
            else
            {
                shells.Add((hole.Vertices, hole.Polygon, PreparedGeometryFactory.Prepare(hole.Polygon), Math.Abs(hole.Polygon.Area), []));
            }
        }

        return shells.Select(static s => (s.Vertices, s.Holes)).ToList();
    }

    private static bool TryCreateLinearRing(
        IReadOnlyList<SceneVertex> rawRing,
        out LinearRing ring,
        out double signedArea)
    {
        ring = null!;
        signedArea = 0d;
        var ringCount = TrimClosingDuplicate(rawRing);
        if (ringCount < 3)
        {
            return false;
        }

        var origin = rawRing[0];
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
        ring = _geometryFactory.CreateLinearRing(coords);

        var areaSum = 0d;
        for (var i = 0; i < ringCount; i++)
        {
            var a = rawRing[i];
            var b = rawRing[(i + 1) % ringCount];
            areaSum += ((a.Longitude - origin.Longitude) * (b.Latitude - origin.Latitude))
                - ((b.Longitude - origin.Longitude) * (a.Latitude - origin.Latitude));
        }

        signedArea = areaSum * 0.5d;
        return Math.Abs(signedArea) > 0d;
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

    private static void AppendPolygonGroupTriangles(
        SceneFeature feature,
        IReadOnlyList<SceneVertex> outerRing,
        List<IReadOnlyList<SceneVertex>> holeRings,
        MetadataV2ExtrusionInfo? extrusion,
        List<double> positions)
    {
        if (!TryCreateLinearRing(outerRing, out var shell, out _))
        {
            return;
        }

        var holes = new List<LinearRing>(holeRings.Count);
        var validHoleVertices = new List<IReadOnlyList<SceneVertex>>(holeRings.Count);
        foreach (var holeRing in holeRings)
        {
            if (TryCreateLinearRing(holeRing, out var hole, out _))
            {
                holes.Add(hole);
                validHoleVertices.Add(holeRing);
            }
        }

        var polygon = _geometryFactory.CreatePolygon(shell, [.. holes]);
        var triangles = PolygonTriangulator.Triangulate(polygon);
        if (extrusion is null)
        {
            AppendTriangulatedFace(triangles, heightOverride: null, reverseWinding: false, positions);
            return;
        }

        var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(feature, extrusion);
        var topZ = baseHeight + SceneExtrusionResolver.ResolveTopHeightMeters(feature, extrusion);
        AppendTriangulatedFace(triangles, topZ, reverseWinding: false, positions);
        AppendTriangulatedFace(triangles, baseHeight, reverseWinding: true, positions);

        AppendWallQuads(outerRing, baseHeight, topZ, positions);
        foreach (var holeVertices in validHoleVertices)
        {
            AppendWallQuads(holeVertices, baseHeight, topZ, positions);
        }
    }

    private static void AppendTriangulatedFace(
        NtsGeometry triangles,
        double? heightOverride,
        bool reverseWinding,
        List<double> positions)
    {
        for (var i = 0; i < triangles.NumGeometries; i++)
        {
            if (triangles.GetGeometryN(i) is not Polygon triangle)
            {
                continue;
            }

            var coords = triangle.ExteriorRing.Coordinates;
            if (coords.Length < 4)
            {
                continue;
            }

            var c0 = coords[0];
            var c1 = reverseWinding ? coords[2] : coords[1];
            var c2 = reverseWinding ? coords[1] : coords[2];
            AppendVertex(new SceneVertex(c0.X, c0.Y, double.IsNaN(c0.Z) ? 0.0 : c0.Z), heightOverride, positions);
            AppendVertex(new SceneVertex(c1.X, c1.Y, double.IsNaN(c1.Z) ? 0.0 : c1.Z), heightOverride, positions);
            AppendVertex(new SceneVertex(c2.X, c2.Y, double.IsNaN(c2.Z) ? 0.0 : c2.Z), heightOverride, positions);
        }
    }

    private static void AppendWallQuads(
        IReadOnlyList<SceneVertex> ring,
        double baseHeight,
        double topZ,
        List<double> positions)
    {
        var ringCount = TrimClosingDuplicate(ring);
        if (ringCount < 3)
        {
            return;
        }

        for (var i = 0; i < ringCount; i++)
        {
            var current = ring[i];
            var next = ring[(i + 1) % ringCount];
            AppendVertex(current, baseHeight, positions);
            AppendVertex(next, baseHeight, positions);
            AppendVertex(next, topZ, positions);

            AppendVertex(current, baseHeight, positions);
            AppendVertex(next, topZ, positions);
            AppendVertex(current, topZ, positions);
        }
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
