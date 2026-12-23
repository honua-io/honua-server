// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.Conversion;

public sealed class I3sGeometryTranscoderTests
{
    [UnitTest]
    public void Transcode_FlatSquare_EmitsHeaderContiguousArraysAndFeatureSection()
    {
        var features = new[] { Square(objectId: 42) };

        var result = I3sGeometryTranscoder.Transcode(features);

        // A flat 4-vertex ring fan-triangulates into 2 triangles = 6 vertices.
        result.VertexCount.Should().Be(6);
        result.FeatureCount.Should().Be(1);

        var expectedLength = I3sGeometryTranscoder.HeaderBytes
            + (6 * I3sGeometryTranscoder.VertexStrideBytes)
            + (1 * I3sGeometryTranscoder.FeatureRecordBytes);
        result.Buffer.Length.Should().Be(expectedLength);

        // Header: vertexCount, featureCount.
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(0, 4)).Should().Be(6u);
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(4, 4)).Should().Be(1u);
    }

    [UnitTest]
    public void Transcode_IsByteIdenticalAcrossRuns()
    {
        var a = I3sGeometryTranscoder.Transcode(new[] { Square(1) });
        var b = I3sGeometryTranscoder.Transcode(new[] { Square(1) });

        a.Buffer.Should().Equal(b.Buffer);
        a.MbsCenterEcef.Should().Equal(b.MbsCenterEcef);
    }

    [UnitTest]
    public void Transcode_FeatureSection_MapsInclusiveFaceRangeBackToObjectId()
    {
        // Two squares -> 12 vertices = 4 triangles. Ids are a contiguous array,
        // then faceRange is the inclusive [first, last] triangle index of each
        // feature (a six-vertex feature is faces [0, 1], not vertex span (0, 6)).
        var features = new[] { Square(100), Square(200) };

        var result = I3sGeometryTranscoder.Transcode(features);

        result.VertexCount.Should().Be(12);
        result.FeatureCount.Should().Be(2);

        var featureIdOffset = I3sGeometryTranscoder.HeaderBytes
            + (result.VertexCount * I3sGeometryTranscoder.VertexStrideBytes);
        var faceRangeOffset = featureIdOffset + (result.FeatureCount * I3sGeometryTranscoder.FeatureIdBytes);

        BinaryPrimitives.ReadUInt64LittleEndian(result.Buffer.AsSpan(featureIdOffset, 8)).Should().Be(100u);
        BinaryPrimitives.ReadUInt64LittleEndian(
            result.Buffer.AsSpan(featureIdOffset + I3sGeometryTranscoder.FeatureIdBytes, 8)).Should().Be(200u);

        // Feature 0 owns triangles [0, 1]; feature 1 owns triangles [2, 3].
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(faceRangeOffset, 4)).Should().Be(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(faceRangeOffset + 4, 4)).Should().Be(1u);
        var secondFace = faceRangeOffset + I3sGeometryTranscoder.FaceRangeBytes;
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(secondFace, 4)).Should().Be(2u);
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(secondFace + 4, 4)).Should().Be(3u);
    }

    [UnitTest]
    public void Transcode_VertexAttributesAreContiguousPerAttributeArrays()
    {
        var result = I3sGeometryTranscoder.Transcode(new[] { Square(1) });
        var vertexCount = result.VertexCount;

        var normalOffset = I3sGeometryTranscoder.HeaderBytes
            + (vertexCount * I3sGeometryTranscoder.PositionBytesPerVertex);
        var uvOffset = normalOffset + (vertexCount * I3sGeometryTranscoder.NormalBytesPerVertex);
        var colorOffset = uvOffset + (vertexCount * I3sGeometryTranscoder.Uv0BytesPerVertex);

        // The second position sits one position-record after the first, not one
        // interleaved 36-byte stride later.
        var secondPosition = I3sGeometryTranscoder.HeaderBytes + I3sGeometryTranscoder.PositionBytesPerVertex;
        Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(secondPosition, 4)))
            .Should().BeLessThan(1000f);

        // uv0 is the zero placeholder; color is opaque white. Both are their own arrays.
        BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(uvOffset, 4)).Should().Be(0f);
        BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(uvOffset + 4, 4)).Should().Be(0f);
        result.Buffer[colorOffset].Should().Be(255);
        result.Buffer[colorOffset + 1].Should().Be(255);
        result.Buffer[colorOffset + 2].Should().Be(255);
        result.Buffer[colorOffset + 3].Should().Be(255);
    }

    [UnitTest]
    public void Transcode_DegenerateFeatureBesideRealGeometry_OmitsEmptyFaceRange()
    {
        var degenerate = new SceneFeature
        {
            Id = 7,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = new[]
                {
                    new SceneVertex(-122.42, 37.77, 10.0),
                    new SceneVertex(-122.42, 37.77, 10.0),
                },
            },
        };

        var result = I3sGeometryTranscoder.Transcode(new[] { degenerate, Square(9) });

        result.FeatureCount.Should().Be(1);
        result.VertexCount.Should().Be(6);
        var featureIdOffset = I3sGeometryTranscoder.HeaderBytes
            + (result.VertexCount * I3sGeometryTranscoder.VertexStrideBytes);
        BinaryPrimitives.ReadUInt64LittleEndian(result.Buffer.AsSpan(featureIdOffset, 8)).Should().Be(9u);
        var faceRangeOffset = featureIdOffset + I3sGeometryTranscoder.FeatureIdBytes;
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(faceRangeOffset, 4)).Should().Be(0u);
        BinaryPrimitives.ReadUInt32LittleEndian(result.Buffer.AsSpan(faceRangeOffset + 4, 4)).Should().Be(1u);
    }

    [UnitTest]
    public void Transcode_RecentersPositionsAboutMbsCenter()
    {
        var result = I3sGeometryTranscoder.Transcode(new[] { Square(1) });

        // The MBS centre is near the Earth's surface in ECEF (|c| ~ 6.37e6 m).
        var magnitude = Math.Sqrt(
            (result.MbsCenterEcef[0] * result.MbsCenterEcef[0])
            + (result.MbsCenterEcef[1] * result.MbsCenterEcef[1])
            + (result.MbsCenterEcef[2] * result.MbsCenterEcef[2]));
        magnitude.Should().BeApproximately(6.37e6, 5e4);

        // The relative position stream must therefore be small-magnitude (the
        // square is ~tens of metres across), not absolute ~6.3e6 ECEF.
        var firstX = BinaryPrimitives.ReadSingleLittleEndian(
            result.Buffer.AsSpan(I3sGeometryTranscoder.HeaderBytes, 4));
        Math.Abs(firstX).Should().BeLessThan(1000f);

        result.MbsRadiusMeters.Should().BeGreaterThan(0.0);
    }

    [UnitTest]
    public void Transcode_NormalsAreUnitLength()
    {
        var result = I3sGeometryTranscoder.Transcode(new[] { Square(1) });

        // Normals are their own array, immediately after every position.
        var baseOffset = I3sGeometryTranscoder.HeaderBytes
            + (result.VertexCount * I3sGeometryTranscoder.PositionBytesPerVertex);
        var nx = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(baseOffset, 4));
        var ny = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(baseOffset + 4, 4));
        var nz = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(baseOffset + 8, 4));
        var length = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        length.Should().BeApproximately(1.0, 1e-5);
    }

    [UnitTest]
    public void Transcode_NonPolygonKind_Throws()
    {
        var point = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Point,
                Vertices = new[] { new SceneVertex(0, 0, null) },
            },
        };

        var act = () => I3sGeometryTranscoder.Transcode(new[] { point });

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void Transcode_EmptyFeatures_Throws()
    {
        var act = () => I3sGeometryTranscoder.Transcode(Array.Empty<SceneFeature>());

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(-1L)]
    [InlineData((long)int.MaxValue + 1)]
    public void Transcode_FeatureIdOutOfOid32Range_ThrowsInvalidOperationException(long id)
    {
        var act = () => I3sGeometryTranscoder.Transcode([Square(id)]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Oid32*");
    }

    [UnitTest]
    public void Transcode_ConcavePolygon_UsesConstrainedTriangulation()
        => I3sGeometryTranscoder.Transcode([CreateLShapeFeature(10)]).VertexCount.Should().Be(12);

    // A part is the outer ring of one polygon and holes are only counted, so a polygon with holes stays filled
    // and a polygon inside another polygon is never cut out of it.
    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(RingOrder.CounterClockwise, RingOrder.CounterClockwise)]
    [InlineData(RingOrder.CounterClockwise, RingOrder.Clockwise)]
    [InlineData(RingOrder.Clockwise, RingOrder.CounterClockwise)]
    [InlineData(RingOrder.Clockwise, RingOrder.Clockwise)]
    public void Transcode_PolygonParts_AreSeparateFilledPolygonsInEitherRingOrder(RingOrder first, RingOrder second)
    {
        var outer = Ordered(SquareRing(-122.4200, 37.7700, 0.0010), first);
        var inside = Ordered(SquareRing(-122.4198, 37.7702, 0.0006), second);
        var apart = Ordered(SquareRing(-122.4100, 37.7700, 0.0010), second);
        var outerArea = TotalTriangleArea(I3sGeometryTranscoder.Transcode([CreatePolygonFeature(20, outer)]));

        var withHole = CreatePolygonFeature(21, outer, [outer]);
        withHole = withHole with { Geometry = withHole.Geometry with { InteriorRingCount = 1 } };
        var nested = CreatePolygonFeature(22, [.. outer, .. inside], [outer, inside]);
        var separate = CreatePolygonFeature(23, [.. outer, .. apart], [outer, apart]);

        TotalTriangleArea(I3sGeometryTranscoder.Transcode([withHole])).Should().BeApproximately(outerArea, outerArea * 0.02);
        TotalTriangleArea(I3sGeometryTranscoder.Transcode([nested])).Should().BeApproximately(outerArea * 1.36, outerArea * 0.02);
        TotalTriangleArea(I3sGeometryTranscoder.Transcode([separate])).Should().BeApproximately(outerArea * 2, outerArea * 0.02);
    }

    [UnitTest]
    public void Transcode_ExtrudedPolygonParts_EachGetTheirOwnRoofFloorAndWalls()
    {
        const int extrudedSquareVertices = 36;
        var outer = SquareRing(-122.4200, 37.7700, 0.0010);
        var inside = SquareRing(-122.4198, 37.7702, 0.0006);

        var result = I3sGeometryTranscoder.Transcode(
            [CreatePolygonFeature(24, [.. outer, .. inside], [outer, inside])],
            new MetadataV2ExtrusionInfo { HeightField = "height", DefaultHeight = 10 });

        result.VertexCount.Should().Be(2 * extrudedSquareVertices);
    }

    public enum RingOrder
    {
        CounterClockwise,
        Clockwise,
    }

    private static List<SceneVertex> SquareRing(double west, double south, double side) =>
    [
        new(west, south, 0),
        new(west + side, south, 0),
        new(west + side, south + side, 0),
        new(west, south + side, 0)
    ];

    private static List<SceneVertex> Ordered(List<SceneVertex> ring, RingOrder order)
        => order == RingOrder.Clockwise ? [.. Enumerable.Reverse(ring)] : ring;

    private static SceneFeature CreateLShapeFeature(long id) => CreatePolygonFeature(id,
    [
        new(-122.4200, 37.7700, 0),
        new(-122.4198, 37.7700, 0),
        new(-122.4198, 37.7701, 0),
        new(-122.4199, 37.7701, 0),
        new(-122.4199, 37.7702, 0),
        new(-122.4200, 37.7702, 0)
    ]);

    private static SceneFeature CreatePolygonFeature(
        long id,
        IReadOnlyList<SceneVertex> vertices,
        IReadOnlyList<IReadOnlyList<SceneVertex>>? parts = null) => new()
        {
            Id = id,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = vertices,
                Parts = parts
            }
        };

    [UnitTest]
    public void Transcode_BothInputWindings_ProduceOutwardRoofNormals()
    {
        var ccw = Square(30);
        var cw = new SceneFeature
        {
            Id = 31,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = ccw.Geometry.Vertices.Reverse().ToList()
            }
        };

        foreach (var feature in new[] { ccw, cw })
        {
            var result = I3sGeometryTranscoder.Transcode([feature]);
            var normalOffset = I3sGeometryTranscoder.HeaderBytes
                + (result.VertexCount * I3sGeometryTranscoder.PositionBytesPerVertex);
            for (var v = 0; v < result.VertexCount; v++)
            {
                var off = normalOffset + (v * I3sGeometryTranscoder.NormalBytesPerVertex);
                var nx = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(off, 4));
                var ny = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(off + 4, 4));
                var nz = BinaryPrimitives.ReadSingleLittleEndian(result.Buffer.AsSpan(off + 8, 4));
                var dot = (nx * result.MbsCenterEcef[0])
                    + (ny * result.MbsCenterEcef[1])
                    + (nz * result.MbsCenterEcef[2]);
                dot.Should().BeGreaterThan(0.0);
            }
        }
    }

    private static double TotalTriangleArea(I3sTranscodedGeometry geometry)
    {
        var area = 0.0;
        var posOffset = I3sGeometryTranscoder.HeaderBytes;
        for (var v = 0; v < geometry.VertexCount; v += 3)
        {
            var o0 = posOffset + (v * I3sGeometryTranscoder.PositionBytesPerVertex);
            var o1 = o0 + I3sGeometryTranscoder.PositionBytesPerVertex;
            var o2 = o1 + I3sGeometryTranscoder.PositionBytesPerVertex;
            double ax = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o1, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0, 4));
            double ay = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o1 + 4, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0 + 4, 4));
            double az = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o1 + 8, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0 + 8, 4));
            double bx = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o2, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0, 4));
            double by = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o2 + 4, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0 + 4, 4));
            double bz = BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o2 + 8, 4)) - BinaryPrimitives.ReadSingleLittleEndian(geometry.Buffer.AsSpan(o0 + 8, 4));
            var cx = (ay * bz) - (az * by);
            var cy = (az * bx) - (ax * bz);
            var cz = (ax * by) - (ay * bx);
            area += 0.5 * Math.Sqrt((cx * cx) + (cy * cy) + (cz * cz));
        }

        return area;
    }

    private static SceneFeature Square(long objectId) => new()
    {
        Id = objectId,
        Geometry = new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.Polygon,
            Vertices = new[]
            {
                new SceneVertex(-122.4200, 37.7700, 10.0),
                new SceneVertex(-122.4199, 37.7700, 10.0),
                new SceneVertex(-122.4199, 37.7701, 10.0),
                new SceneVertex(-122.4200, 37.7701, 10.0),
            },
        },
    };
}
