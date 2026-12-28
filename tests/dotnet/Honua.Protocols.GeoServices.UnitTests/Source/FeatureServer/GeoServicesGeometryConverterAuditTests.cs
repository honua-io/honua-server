// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.GeoServices.Tests.Source.FeatureServer;

public sealed class GeoServicesGeometryConverterAuditTests
{
    private static readonly GeometryLimits TwoDecimalPlaces = new()
    {
        MaxVerticesPerGeometry = 0,
        MaxCoordinatePrecision = 2,
        SimplifyTolerance = null
    };

    [UnitTest]
    public void ConvertWkbToGeoServicesGeometry_MeasuredPoint_RoundsOnlyXAndY()
    {
        var point = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
            WriteMeasuredWkb(new Point(new CoordinateZM(-1.125, 1.125, -2.125, 2.125))), geometryLimits: TwoDecimalPlaces);

        point.Should().NotBeNull();
        (point!.X, point.Y, point.Z, point.M).Should().Be((-1.13, 1.13, -2.125, 2.125));
    }

    [UnitTest]
    public void ConvertWkbToGeoServicesGeometry_MeasuredLine_RoundsOnlyXAndY()
    {
        var line = new LineString(
            [new CoordinateZM(-1.125, 1.125, -2.125, 2.125), new CoordinateZM(3.375, -3.375, 4.625, -4.625)]);

        var converted = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
            WriteMeasuredWkb(line), geometryLimits: TwoDecimalPlaces);

        var path = converted!.Paths.Should().ContainSingle().Subject;
        path.Should().HaveCount(2);
        path[0].Should().Equal(-1.13, 1.13, -2.125, 2.125);
        path[1].Should().Equal(3.38, -3.38, 4.625, -4.625);
    }

    private static byte[] WriteMeasuredWkb(Geometry geometry)
        => new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true).Write(geometry);

    [UnitTest]
    public void SRV_GS_019_ConvertPolygon_WithNestedLake_AssignsHoleToSmallestContainingShell()
    {
        var geometry = new GeoServicesGeometry
        {
            Rings =
            [
                ClockwiseSquare(0, 0, 20, 20),
                CounterClockwiseSquare(2, 2, 18, 18),
                ClockwiseSquare(5, 5, 15, 15),
                CounterClockwiseSquare(7, 7, 13, 13)
            ]
        };

        var converted = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry));

        var polygons = ((MultiPolygon)converted).Geometries.Cast<Polygon>().OrderByDescending(polygon => polygon.Area).ToArray();
        polygons.Should().HaveCount(2);
        polygons[0].NumInteriorRings.Should().Be(1);
        polygons[1].NumInteriorRings.Should().Be(1);
        polygons[1].GetInteriorRingN(0).EnvelopeInternal.Should().BeEquivalentTo(new Envelope(7, 13, 7, 13));
        converted.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void SRV_GS_019_ConvertPolygon_WithConcentricRings_AssignsEachHoleToShellContainingWholeRing()
    {
        // The interior point of the 2..18 hole lies at the center, which the nested 4..16 island also
        // covers; the hole must still belong to the 0..20 shell because only that shell contains the
        // whole hole ring.
        var geometry = new GeoServicesGeometry
        {
            Rings =
            [
                ClockwiseSquare(0, 0, 20, 20),
                CounterClockwiseSquare(2, 2, 18, 18),
                ClockwiseSquare(4, 4, 16, 16),
                CounterClockwiseSquare(6, 6, 14, 14)
            ]
        };

        var converted = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry));

        converted.IsValid.Should().BeTrue();
        var polygons = ((MultiPolygon)converted).Geometries.Cast<Polygon>().OrderByDescending(polygon => polygon.Area).ToArray();
        polygons.Should().HaveCount(2);
        polygons[0].Shell.EnvelopeInternal.Should().BeEquivalentTo(new Envelope(0, 20, 0, 20));
        polygons[0].NumInteriorRings.Should().Be(1);
        polygons[0].GetInteriorRingN(0).EnvelopeInternal.Should().BeEquivalentTo(new Envelope(2, 18, 2, 18));
        polygons[1].Shell.EnvelopeInternal.Should().BeEquivalentTo(new Envelope(4, 16, 4, 16));
        polygons[1].NumInteriorRings.Should().Be(1);
        polygons[1].GetInteriorRingN(0).EnvelopeInternal.Should().BeEquivalentTo(new Envelope(6, 14, 6, 14));
        converted.Area.Should().Be((20 * 20) - (16 * 16) + (12 * 12) - (8 * 8));
    }

    [UnitTheory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 2, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public void ConvertPolygon_WithClockwiseNestedShells_PreservesIslandRegardlessOfRingOrder(
        int first, int second, int third)
    {
        double[][][] ordered =
            [ClockwiseSquare(0, 0, 20, 20), ClockwiseSquare(2, 2, 18, 18), ClockwiseSquare(5, 5, 15, 15)];
        AssertNestedShellsPreserveIsland([ordered[first], ordered[second], ordered[third]]);
    }

    [UnitTheory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 2, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public void ConvertPolygon_WithCounterClockwiseNestedShells_PreservesIslandRegardlessOfRingOrder(
        int first, int second, int third)
    {
        double[][][] ordered =
            [CounterClockwiseSquare(0, 0, 20, 20), CounterClockwiseSquare(2, 2, 18, 18), CounterClockwiseSquare(5, 5, 15, 15)];
        AssertNestedShellsPreserveIsland([ordered[first], ordered[second], ordered[third]]);
    }

    private static void AssertNestedShellsPreserveIsland(double[][][] rings)
    {
        var converted = new WKBReader().Read(
            GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(new GeoServicesGeometry { Rings = rings }));

        converted.IsValid.Should().BeTrue();
        var polygons = converted.Should().BeOfType<MultiPolygon>().Which
            .Geometries.Cast<Polygon>().OrderByDescending(p => p.Area).ToArray();
        polygons.Should().HaveCount(2);
        polygons[0].Shell.EnvelopeInternal.Should().BeEquivalentTo(new Envelope(0, 20, 0, 20));
        polygons[0].NumInteriorRings.Should().Be(1);
        polygons[0].GetInteriorRingN(0).EnvelopeInternal.Should().BeEquivalentTo(new Envelope(2, 18, 2, 18));
        polygons[1].Shell.EnvelopeInternal.Should().BeEquivalentTo(new Envelope(5, 15, 5, 15));
        polygons[1].NumInteriorRings.Should().Be(0);
        converted.Area.Should().Be((20 * 20) - (16 * 16) + (10 * 10));
    }

    [UnitTest]
    public void ConvertPolygon_WithEqualAreaCoveringShells_AssignsHoleToFirstInputShell()
    {
        // Horizontal and vertical rectangles both have area 200 and cover the 2..8 hole; whichever
        // order the spatial index traverses them, the first input shell must receive the hole.
        var horizontal = ClockwiseSquare(0, 0, 20, 10);
        var vertical = ClockwiseSquare(0, 0, 10, 20);
        var hole = CounterClockwiseSquare(2, 2, 8, 8);

        var firstCase = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(
            new GeoServicesGeometry { Rings = [horizontal, vertical, hole] }));
        var secondCase = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(
            new GeoServicesGeometry { Rings = [vertical, horizontal, hole] }));

        var firstPolygons = ((MultiPolygon)firstCase).Geometries.Cast<Polygon>().ToArray();
        firstPolygons.Single(p => p.Shell.EnvelopeInternal.Equals(new Envelope(0, 20, 0, 10))).NumInteriorRings.Should().Be(1);
        firstPolygons.Single(p => p.Shell.EnvelopeInternal.Equals(new Envelope(0, 10, 0, 20))).NumInteriorRings.Should().Be(0);

        var secondPolygons = ((MultiPolygon)secondCase).Geometries.Cast<Polygon>().ToArray();
        secondPolygons.Single(p => p.Shell.EnvelopeInternal.Equals(new Envelope(0, 10, 0, 20))).NumInteriorRings.Should().Be(1);
        secondPolygons.Single(p => p.Shell.EnvelopeInternal.Equals(new Envelope(0, 20, 0, 10))).NumInteriorRings.Should().Be(0);
    }

    [UnitTest]
    public void ConvertPolygon_WithPromotedShell_AssignsSubsequentHoleToPromotedShell()
    {
        var geometry = new GeoServicesGeometry
        {
            Rings =
            [
                ClockwiseSquare(100, 100, 110, 110),
                CounterClockwiseSquare(0, 0, 20, 20),
                CounterClockwiseSquare(5, 5, 15, 15)
            ]
        };

        var converted = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry));

        converted.Should().BeOfType<MultiPolygon>();
        var multi = (MultiPolygon)converted;
        multi.IsValid.Should().BeTrue();
        var polygons = multi.Geometries.Cast<Polygon>().ToArray();
        polygons.Should().HaveCount(2);
        var promoted = polygons.Single(p => p.Shell.EnvelopeInternal.Equals(new Envelope(0, 20, 0, 20)));
        promoted.NumInteriorRings.Should().Be(1);
        promoted.GetInteriorRingN(0).EnvelopeInternal.Should().BeEquivalentTo(new Envelope(5, 15, 5, 15));
    }

    [UnitTest]
    public void ConvertPolygon_WithManySameOrientationDisjointShells_ReturnsValidMultiPolygon()
    {
        var rings = Enumerable.Range(0, 500)
            .Select(i => ClockwisePolygon((i % 25) * 10.0, (i / 25) * 10.0))
            .ToArray();

        var geometry = new GeoServicesGeometry { Rings = rings };
        var converted = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry));

        converted.Should().BeOfType<MultiPolygon>();
        var multi = (MultiPolygon)converted;
        multi.IsValid.Should().BeTrue();
        multi.NumGeometries.Should().Be(500);
        multi.Geometries.Cast<Polygon>().Should().OnlyContain(p => p.NumInteriorRings == 0);
    }

    [UnitTest]
    public void ConvertPolygon_WithExcessiveOverlappingSameOrientationShells_ThrowsArgumentException()
    {
        var rings = Enumerable.Range(1, 2_000)
            .Select(i => ClockwiseSquare(-i, -i, i, i))
            .ToArray();
        var geometry = new GeoServicesGeometry { Rings = rings };

        var act = () => GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(geometry);

        act.Should().Throw<ArgumentException>().WithMessage("*shell containment*");
    }

    [UnitTest]
    public void ConvertPolygon_WithExcessiveOverlappingHoles_ThrowsArgumentException()
    {
        var shells = Enumerable.Range(1, 1_100)
            .Select(i => ClockwiseSquare(-i - 10, -i - 10, i + 10, i + 10));
        var holes = Enumerable.Range(1, 1_100)
            .Select(i => CounterClockwiseSquare(-i, -i, i, i));
        var geometry = new GeoServicesGeometry { Rings = [.. shells, .. holes] };

        var act = () => GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(geometry);

        act.Should().Throw<ArgumentException>().WithMessage("*shell containment*");
    }

    [UnitTest]
    public void ConvertPolygon_WithOverlappingSameOrientationShells_KeepsBothShells()
    {
        var geometry = new GeoServicesGeometry { Rings = [ClockwiseSquare(0, 0, 10, 10), ClockwiseSquare(5, 5, 15, 15)] };

        var converted = new WKBReader().Read(GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry));

        converted.Should().BeOfType<MultiPolygon>().Which.Geometries.Cast<Polygon>()
            .Should().HaveCount(2).And.OnlyContain(polygon => polygon.NumInteriorRings == 0);
    }

    [UnitTest]
    public void ConvertPolygon_WithRingsThatKeepLeavingEachOther_ThrowsArgumentException()
        => AssertRefused(Enumerable.Range(0, 800).Select(RingWithLateSpike));

    [UnitTest]
    public void ConvertPolygon_WithHolesThatKeepLeavingTheirShells_ThrowsArgumentException()
        => AssertRefused(Enumerable.Range(0, 800).Select(RingWithLateSpike).Select((ring, i) => i < 400 ? ring : [.. ring.Reverse()]));

    private static void AssertRefused(IEnumerable<double[][]> rings)
    {
        var geometry = new GeoServicesGeometry { Rings = [.. rings] };

        var act = () => GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(geometry);

        act.Should().Throw<ArgumentException>().WithMessage("*shell containment*");
    }

    [UnitTest]
    public void ConvertGeoServicesJsonToWkb_GeometriesOfOneRequest_ShareTheRingWork()
    {
        var rings = Enumerable.Range(0, 40).Select(RingWithLateSpike).ToArray();
        var json = JsonSerializer.Serialize(new { rings });
        var converter = new GeometryConverter();

        converter.ConvertGeoServicesJsonToWkb(json).Should().NotBeEmpty();
        var act = () => Enumerable.Range(0, 50).Select(_ => converter.ConvertGeoServicesJsonToWkb(json)).ToArray();

        act.Should().Throw<ArgumentException>().WithMessage("*shell containment*");
    }

    [UnitTest]
    public void ConvertPolygon_WithLargeDetailedShellAndManyHoles_KeepsEveryHole()
    {
        var holes = Enumerable.Range(0, 900).Select(i => WavyRing(new((i % 30 * 50) - 725, (i / 30 * 50) - 725), 20, vertices: 40).Reverse().ToArray());

        var converted = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
            new GeoServicesGeometry { Rings = [WavyRing(new(0, 0), 1_500, vertices: 40_000), .. holes] });

        converted.Should().BeOfType<Polygon>().Which.NumInteriorRings.Should().Be(900);
    }

    [UnitTest]
    public void ConvertPolygon_WithManyHolesTouchingADetailedShell_KeepsEveryHole()
    {
        var teeth = Enumerable.Range(0, 1_000).SelectMany(i => new double[][] { [i, 10], [i + 0.5, 9] });
        double[][] shell = [[0, 0], .. teeth, [1_000, 10], [1_000, 0], [0, 0]];
        var holes = Enumerable.Range(0, 1_000)
            .Select(i => new double[][] { [i + 0.5, 9], [i + 0.3, 8], [i + 0.7, 8], [i + 0.5, 9] });

        var converted = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry { Rings = [shell, .. holes] });

        converted.Should().BeOfType<Polygon>().Which.NumInteriorRings.Should().Be(1_000);
    }

    [UnitTest]
    public void ConvertPolygon_WithManyHolesAtOneVertexOfADetailedShell_ThrowsArgumentException()
    {
        var petals = Enumerable.Range(1, 4_000).SelectMany(i => new double[][] { [i, 10_000], [i + 0.5, 10_000], [0, 0] });
        double[][] shell = [[0, 0], .. petals];
        var holes = Enumerable.Range(1, 4).Select(i => new double[][] { [0, 0], [i, 9_000], [i + 0.4, 9_000], [0, 0] }.Reverse().ToArray());

        AssertRefused([shell, .. holes]);
    }

    [UnitTest]
    public void ConvertPolygon_WithManyHolesOutsideTheShells_KeepsEveryRing()
    {
        var outside = Enumerable.Range(0, 5_000).Select(i => CounterClockwiseSquare(i * 2, -10, (i * 2) + 1, -9));
        var inside = Enumerable.Range(0, 5_000).Select(i => CounterClockwiseSquare(1, (i * 2) + 1, 9_999, (i * 2) + 2));

        var converted = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
            new GeoServicesGeometry { Rings = [ClockwiseSquare(0, 0, 10_001, 10_001), .. outside, .. inside] });

        var polygons = converted.Should().BeOfType<MultiPolygon>().Which.Geometries.Cast<Polygon>().ToArray();
        polygons.Should().HaveCount(5_001);
        polygons.Sum(polygon => polygon.NumInteriorRings).Should().Be(5_000);
    }

    [UnitTest]
    public void WriteWkb_LargePolygon_KeepsEveryRing()
    {
        var holes = Enumerable.Range(0, 20_000).Select(i => CounterClockwiseSquare((i * 2) + 1, 1, (i * 2) + 2, 2));
        var polygon = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
            new GeoServicesGeometry { Rings = [ClockwiseSquare(0, 0, 50_000, 3), .. holes] })!;
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var wkb = GeoServicesGeometryConverter.WriteWkb(polygon);

        (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(20L * wkb.Length);
        ((Polygon)new NetTopologySuite.IO.WKBReader().Read(wkb)).NumInteriorRings.Should().Be(20_000);
    }

    [UnitTest]
    public void ConvertPolygon_WithManyNestedContours_PairsEachHoleWithItsShell()
    {
        var contours = Enumerable.Range(0, 400)
            .Select(i => WavyRing(new(0, 0), 1_000 - (2 * i), vertices: 200))
            .Select((ring, i) => i % 2 == 0 ? ring : [.. ring.Reverse()]);

        var converted = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry { Rings = [.. contours] });

        converted.Should().BeOfType<MultiPolygon>().Which.Geometries.Cast<Polygon>()
            .Should().HaveCount(200).And.OnlyContain(polygon => polygon.NumInteriorRings == 1);
    }

    [UnitTest]
    public void ConvertPolygon_WithReversedSinglePolygonAndCenteredHole_MatchesStandardArea()
    {
        var standard = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
            new GeoServicesGeometry { Rings = [ClockwiseSquare(0, 0, 10, 10), CounterClockwiseSquare(4, 4, 6, 6)] });
        var reversed = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
            new GeoServicesGeometry { Rings = [CounterClockwiseSquare(0, 0, 10, 10), ClockwiseSquare(4, 4, 6, 6)] });

        reversed.IsValid.Should().BeTrue();
        reversed.EqualsTopologically(standard).Should().BeTrue();
        reversed.Covers(new Point(1, 1)).Should().BeTrue();
        reversed.Covers(new Point(5, 5)).Should().BeFalse();
    }

    [UnitTest]
    public void ConvertPolygon_WithReversedMultiPartAndHoles_MatchesStandardArea()
    {
        var standard = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry
        {
            Rings =
            [
                ClockwiseSquare(0, 0, 10, 10),
                ClockwiseSquare(20, 0, 30, 10),
                CounterClockwiseSquare(4, 4, 6, 6),
                CounterClockwiseSquare(24, 4, 26, 6)
            ]
        });
        var reversed = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry
        {
            Rings =
            [
                CounterClockwiseSquare(0, 0, 10, 10),
                CounterClockwiseSquare(20, 0, 30, 10),
                ClockwiseSquare(4, 4, 6, 6),
                ClockwiseSquare(24, 4, 26, 6)
            ]
        });

        reversed.IsValid.Should().BeTrue();
        reversed.EqualsTopologically(standard).Should().BeTrue();
    }

    [UnitTest]
    public void ConvertPolygon_WithReversedConcentricRings_PreservesIslandAndHoles()
    {
        var standard = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry
        {
            Rings =
            [
                ClockwiseSquare(0, 0, 20, 20),
                CounterClockwiseSquare(2, 2, 18, 18),
                ClockwiseSquare(4, 4, 16, 16),
                CounterClockwiseSquare(6, 6, 14, 14)
            ]
        });
        var reversed = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(new GeoServicesGeometry
        {
            Rings =
            [
                CounterClockwiseSquare(0, 0, 20, 20),
                ClockwiseSquare(2, 2, 18, 18),
                CounterClockwiseSquare(4, 4, 16, 16),
                ClockwiseSquare(6, 6, 14, 14)
            ]
        });

        reversed.IsValid.Should().BeTrue();
        reversed.EqualsTopologically(standard).Should().BeTrue();
        reversed.Area.Should().Be((20 * 20) - (16 * 16) + (12 * 12) - (8 * 8));
    }

    [UnitTest]
    public void ConvertPolygon_WithReversedExcessiveOverlappingRings_ThrowsArgumentException()
    {
        var shells = Enumerable.Range(1, 1_100).Select(i => CounterClockwiseSquare(-i - 10, -i - 10, i + 10, i + 10));
        var holes = Enumerable.Range(1, 1_100).Select(i => ClockwiseSquare(-i, -i, i, i));

        AssertRefused([.. shells, .. holes]);
    }

    private static double[][] WavyRing(Coordinate center, double radius, int vertices)
    {
        var points = Enumerable.Range(0, vertices)
            .Select(i => (Radius: radius * (i % 2 == 0 ? 1 : 0.999), Angle: -2 * Math.PI * i / vertices))
            .Select(point => new[] { center.X + (point.Radius * Math.Cos(point.Angle)), center.Y + (point.Radius * Math.Sin(point.Angle)) })
            .ToList();
        return [.. points, points[0]];
    }

    // Smaller rings start inside every larger one and leave it only through the spike at their end.
    private static double[][] RingWithLateSpike(int index)
    {
        const int vertices = 200;
        var circle = Enumerable.Range(1, vertices)
            .Select(i => (Radius: (20_000d - (5 * index)) * (i % 2 == 0 ? 1 : 0.9), Angle: -2 * Math.PI * i / (vertices + 2)))
            .Select(point => new[] { point.Radius * Math.Cos(point.Angle), point.Radius * Math.Sin(point.Angle) });
        return [[10, 0], .. circle, [19_000 - index, 12_000 + (3 * index)], [15_000, 100], [10, 0]];
    }

    private static double[][] ClockwisePolygon(double minX, double minY)
    {
        const double size = 4.0;
        const int verticesPerEdge = 12;
        var coords = new List<double[]>((verticesPerEdge * 4) + 1);
        for (var i = 0; i < verticesPerEdge; i++)
        {
            coords.Add([minX, minY + (size * i / verticesPerEdge)]);
        }

        for (var i = 0; i < verticesPerEdge; i++)
        {
            coords.Add([minX + (size * i / verticesPerEdge), minY + size]);
        }

        for (var i = 0; i < verticesPerEdge; i++)
        {
            coords.Add([minX + size, minY + size - (size * i / verticesPerEdge)]);
        }

        for (var i = 0; i < verticesPerEdge; i++)
        {
            coords.Add([minX + size - (size * i / verticesPerEdge), minY]);
        }

        coords.Add([minX, minY]);
        return coords.ToArray();
    }

    private static double[][] ClockwiseSquare(double minX, double minY, double maxX, double maxY) =>
    [
        [minX, minY], [minX, maxY], [maxX, maxY], [maxX, minY], [minX, minY]
    ];

    private static double[][] CounterClockwiseSquare(double minX, double minY, double maxX, double maxY) =>
    [
        [minX, minY], [maxX, minY], [maxX, maxY], [minX, maxY], [minX, minY]
    ];
}
