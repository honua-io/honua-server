// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.GeoServicesRest.Tests;

public class GeoServicesJsonWkbWriterTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_NullElement_ReturnsNull()
    {
        Assert.Null(GeoServicesJsonWkbWriter.Write(geometry: null, MetadataV2GeometryType.Point));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_Point_EmitsLittleEndianPointWkb()
    {
        var element = Parse("""{"x": -122.4, "y": 47.6}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Point);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]); // little endian
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)));
        Assert.Equal(-122.4, BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(5, 8)));
        Assert.Equal(47.6, BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(13, 8)));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_MultiPoint_EmitsMultiPointWkbWithChildCount()
    {
        var element = Parse("""{"points": [[1, 2], [3, 4], [5, 6]]}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.MultiPoint);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4)));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolylineSinglePath_EmitsLineStringWkb()
    {
        var element = Parse("""{"paths": [[[0, 0], [1, 1], [2, 0]]]}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.LineString);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4))); // LineString
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4))); // point count
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolylineMultiplePaths_EmitsMultiLineStringWkb()
    {
        var element = Parse("""{"paths": [[[0,0],[1,1]],[[2,2],[3,3]]]}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.MultiLineString);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4))); // MultiLineString
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4))); // line count
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_Polygon_EmitsPolygonWkb()
    {
        var element = Parse("""{"rings": [[[0,0],[1,0],[1,1],[0,1],[0,0]]]}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4))); // Polygon
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4))); // ring count
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(9, 4))); // points in first ring
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolygonTwoShellRings_EmitsMultiPolygonWkb()
    {
        // A GSR rings[] payload carrying two clockwise
        // (negative signed-area) exterior shells must classify as two distinct
        // polygons and serialize as a WKB MultiPolygon (type 6), not collapse
        // into a single Polygon (type 3) with the second shell treated as a hole.
        // The two rings are spatially disjoint and both wound clockwise so the
        // signed-area orientation check assigns each to its own shell.
        var element = Parse(
            """{"rings": [[[0,0],[0,1],[1,1],[1,0],[0,0]],[[10,10],[10,11],[11,11],[11,10],[10,10]]]}""");

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        Assert.Equal(0x01, wkb![0]); // little endian
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4))); // MultiPolygon
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4))); // two member polygons

        // First member polygon begins at offset 9: byte order + type (3) + ring count (1).
        Assert.Equal(0x01, wkb[9]);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(10, 4))); // Polygon
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(14, 4))); // single shell ring
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CheckedBufferSize_WithCountThatOverflowsInt32_Throws()
    {
        // A hostile/oversized coordinate count must be
        // multiplied out in 64-bit arithmetic and rejected against the 256 MiB
        // WKB cap, rather than overflowing Int32 into a wrong-sized (or negative)
        // allocation. int.MaxValue points at 16 bytes each is ~32 GiB, far above
        // the cap, so the guard throws before any buffer is allocated.
        Assert.Throws<InvalidOperationException>(
            () => GeoServicesJsonWkbWriter.CheckedBufferSize(headerBytes: 4, count: int.MaxValue, elementSize: 16));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CheckedBufferSize_WithReasonableCount_ReturnsComputedSize()
    {
        // A modest count stays under the cap and returns header + count * stride.
        var size = GeoServicesJsonWkbWriter.CheckedBufferSize(headerBytes: 4, count: 10, elementSize: 16);

        Assert.Equal(4 + (10 * 16), size);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CheckedTotalSize_WithRunningSumAboveCap_Throws()
    {
        // The accumulated multi-part total is validated in 64-bit before the cast
        // back to int, so summing many near-cap sub-buffers cannot overflow Int32.
        Assert.Throws<InvalidOperationException>(
            () => GeoServicesJsonWkbWriter.CheckedTotalSize((256L * 1024 * 1024) + 1));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_EmptyPolygonAndPolyline_ReturnsNullGeometry()
    {
        var polygon = Parse("""{"rings": []}""");
        var polyline = Parse("""{"paths": []}""");

        Assert.Null(GeoServicesJsonWkbWriter.Write(polygon, MetadataV2GeometryType.Polygon));
        Assert.Null(GeoServicesJsonWkbWriter.Write(polyline, MetadataV2GeometryType.MultiLineString));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_UnsupportedShape_Throws()
    {
        var element = Parse("""{"hello": "world"}""");

        Assert.Throws<InvalidOperationException>(() => GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Point));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolygonCcwShellWithCwHole_KeepsOuterAsShellAndHoleAsHole()
    {
        // Non-conformant CCW outer square (area +100) containing a CW inner hole (area -36).
        var element = Parse(
            """
            {
              "rings": [
                [[0,0],[10,0],[10,10],[0,10],[0,0]],
                [[2,2],[2,8],[8,8],[8,2],[2,2]]
              ]
            }
            """);

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        var polygons = ReadWkbPolygons(wkb!);
        Assert.Single(polygons);
        Assert.Equal(2, polygons[0].Count);
        // Exterior ring (index 0) must be the outer 0..10 ring, not the inner 2..8 hole.
        Assert.Equal((0.0, 0.0), polygons[0][0][0]);
        Assert.Equal((2.0, 2.0), polygons[0][1][0]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolygonCcwShellWithDegenerateRing_DoesNotNestOuterAsHole()
    {
        // CCW outer square (area +100) alongside a collinear zero-area ring.
        var element = Parse(
            """
            {
              "rings": [
                [[0,0],[10,0],[10,10],[0,10],[0,0]],
                [[0,0],[1,0],[2,0],[0,0]]
              ]
            }
            """);

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        var polygons = ReadWkbPolygons(wkb!);
        // The CCW outer square must appear as a shell (ring 0 of its polygon), never as a hole inside the degenerate ring.
        Assert.Contains(polygons, p => p.Count == 1 && p[0].Count == 5 && p[0][0] == (0.0, 0.0) && p[0][1] == (10.0, 0.0));
        Assert.DoesNotContain(polygons, p => p.Count > 1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_MultiPolygonHoleTouchingSecondShellAtFirstVertex_AttachesToSecondShell()
    {
        // Shell 0: CW square at [0..10, 0..10].
        // Shell 1: CW square at [20..30, 0..10].
        // Hole: CCW ring inside Shell 1 touching its right edge x=30 at Coords[0] = (30, 5).
        // The first vertex lies on the boundary, so a ray cast alone cannot place the hole.
        var element = Parse(
            """
            {
              "rings": [
                [[0,0],[0,10],[10,10],[10,0],[0,0]],
                [[20,0],[20,10],[30,10],[30,0],[20,0]],
                [[30,5],[26,8],[22,5],[26,2],[30,5]]
              ]
            }
            """);

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        var polygons = ReadWkbPolygons(wkb!);
        Assert.Equal(2, polygons.Count);
        Assert.Single(polygons[0]);
        Assert.Equal(2, polygons[1].Count);
        Assert.Equal((30.0, 5.0), polygons[1][1][0]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_MultiPolygonInscribedHoleTouchingAllShellEdges_AttachesToContainingShell()
    {
        // Shell 0: CW square at [0..10, 0..10].
        // Shell 1: CW square at [20..30, 0..10].
        // Hole: CCW diamond inside Shell 1 whose vertices ALL lie on Shell 1's boundary,
        // starting at the top edge midpoint (25, 10) where +X ray cast returns false.
        var element = Parse(
            """
            {
              "rings": [
                [[0,0],[0,10],[10,10],[10,0],[0,0]],
                [[20,0],[20,10],[30,10],[30,0],[20,0]],
                [[25,10],[20,5],[25,0],[30,5],[25,10]]
              ]
            }
            """);

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Polygon);

        Assert.NotNull(wkb);
        var polygons = ReadWkbPolygons(wkb!);
        Assert.Equal(2, polygons.Count);
        Assert.Single(polygons[0]);
        Assert.Equal(2, polygons[1].Count);
        Assert.Equal((25.0, 10.0), polygons[1][1][0]);
    }

    private static List<List<List<(double X, double Y)>>> ReadWkbPolygons(byte[] wkb)
    {
        var span = wkb.AsSpan();
        var type = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(1, 4));
        var polygons = new List<List<List<(double X, double Y)>>>();
        if (type == 3u)
        {
            var (rings, _) = ReadWkbPolygonRings(span, 5);
            polygons.Add(rings);
        }
        else if (type == 6u)
        {
            var count = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(5, 4));
            var offset = 9;
            for (var p = 0; p < count; p++)
            {
                var (rings, nextOffset) = ReadWkbPolygonRings(span, offset + 5);
                polygons.Add(rings);
                offset = nextOffset;
            }
        }
        else
        {
            Assert.Fail($"Expected WKB Polygon (3) or MultiPolygon (6), got {type}.");
        }

        return polygons;
    }

    private static (List<List<(double X, double Y)>> Rings, int NextOffset) ReadWkbPolygonRings(
        ReadOnlySpan<byte> span,
        int offset)
    {
        var ringCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;
        var rings = new List<List<(double X, double Y)>>((int)ringCount);
        for (var r = 0; r < ringCount; r++)
        {
            var pointCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            var points = new List<(double X, double Y)>((int)pointCount);
            for (var i = 0; i < pointCount; i++)
            {
                var x = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(offset, 8));
                var y = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(offset + 8, 8));
                offset += 16;
                points.Add((x, y));
            }
            rings.Add(points);
        }
        return (rings, offset);
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_DisjointShellsAndHoles_BboxPrefilterStaysWithinCandidateBudget()
    {
        const int pairCount = 500;
        var rings = new List<string>(pairCount * 2);
        for (var i = 0; i < pairCount; i++)
        {
            var x = i * 10;
            rings.Add($"[[{x},0],[{x},8],[{x + 8},8],[{x + 8},0],[{x},0]]");
            rings.Add($"[[{x + 2},2],[{x + 6},2],[{x + 6},6],[{x + 2},6],[{x + 2},2]]");
        }

        var geometry = Parse("{\"rings\":[" + string.Join(',', rings) + "]}");
        var wkb = GeoServicesJsonWkbWriter.Write(geometry, MetadataV2GeometryType.MultiPolygon)!;
        var polygons = ReadWkbPolygons(wkb);

        Assert.Equal(pairCount, polygons.Count);
        Assert.All(polygons, static p => Assert.Equal(2, p.Count));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_NestedShellsAndHolesOverCandidateBudget_ThrowsInvalidOperationException()
    {
        const int ringCount = 500;
        var rings = new List<string>(ringCount * 2);
        for (var i = 0; i < ringCount; i++)
        {
            var outer = 1_000 + i;
            var offset = i * 0.1;
            rings.Add($"[[0,0],[0,{outer}],[{outer},{outer}],[{outer},{outer - 1}],[1,{outer - 1}],[1,0],[0,0]]");
            rings.Add($"[[{10 + offset},{10 + offset}],[{12 + offset},{10 + offset}],[{12 + offset},{12 + offset}],[{10 + offset},{12 + offset}],[{10 + offset},{10 + offset}]]");
        }

        var geometry = Parse("{\"rings\":[" + string.Join(',', rings) + "]}");
        var ex = Assert.Throws<InvalidOperationException>(() =>
            GeoServicesJsonWkbWriter.Write(geometry, MetadataV2GeometryType.MultiPolygon));

        Assert.Contains(
            GeoServicesJsonWkbWriter.MaxHoleToShellCandidates.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ex.Message);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"x":null}""")]
    [InlineData("""{"x":"NaN"}""")]
    public void Write_EmptyPointWithoutY_ReturnsNull(string json)
    {
        var element = Parse(json);

        Assert.Null(GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Point));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PointWithFiniteXMissingY_ThrowsInvalidOperationException()
    {
        var element = Parse("""{"x": 1.5}""");

        Assert.Throws<InvalidOperationException>(
            () => GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.Point));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Write_PolygonWithUncontainedHoleRing_PromotesOrphanRingToStandaloneShell()
    {
        var element = Parse(
            """
            {
              "rings": [
                [[0,0],[0,10],[10,10],[10,0],[0,0]],
                [[20,0],[30,0],[30,10],[20,10],[20,0]]
              ]
            }
            """);

        var wkb = GeoServicesJsonWkbWriter.Write(element, MetadataV2GeometryType.MultiPolygon);

        Assert.NotNull(wkb);
        var polygons = ReadWkbPolygons(wkb!);
        Assert.Equal(2, polygons.Count);
        Assert.All(polygons, static polygon => Assert.Single(polygon));
    }
}
