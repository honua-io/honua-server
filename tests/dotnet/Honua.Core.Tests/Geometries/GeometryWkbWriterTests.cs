// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Geometries;

public sealed class GeometryWkbWriterTests
{
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    public static TheoryData<string> GeometryNames => [.. Geometries.Keys];

    private static readonly Dictionary<string, Geometry> Geometries = new()
    {
        ["point"] = Point(4326),
        ["empty polygon"] = Factory.CreatePolygon(),
        ["empty polygon with empty holes"] = Factory.CreatePolygon(Factory.CreateLinearRing(), EmptyRings(150)),
        ["polygon without holes"] = PolygonWithHoles(0),
        ["polygon with 99 holes"] = PolygonWithHoles(99),
        ["polygon with 100 holes"] = PolygonWithHoles(100),
        ["polygon with empty holes"] = Factory.CreatePolygon(PolygonWithHoles(0).Shell, EmptyRings(150)),
        ["multipolygon"] = Factory.CreateMultiPolygon([PolygonWithHoles(150), PolygonWithHoles(0), PolygonWithHoles(120)]),
        ["multipolygon with another SRID inside"] = Factory.CreateMultiPolygon([(Polygon)WithSrid(PolygonWithHoles(150), 3857), PolygonWithHoles(1)]),
        ["collection"] = Factory.CreateGeometryCollection(
        [
            Factory.CreateLineString([new CoordinateZM(1, 2, 3, 4), new CoordinateZM(5, 6, 7, 8)]),
            Factory.CreateGeometryCollection([PolygonWithHoles(150), Factory.CreateMultiPoint(), Factory.CreatePoint()]),
        ]),
        ["collection with another SRID two levels down"] = Factory.CreateGeometryCollection(
        [
            PolygonWithHoles(150),
            Factory.CreateGeometryCollection([Point(3857), Point(4326)]),
            Factory.CreateMultiPoint([Point(3857), Point(4326)]),
            Factory.CreateMultiLineString([(LineString)WithSrid(Factory.CreateLineString([new(1, 2), new(3, 4)]), 3857)]),
        ]),
    };

    [UnitTheory]
    [MemberData(nameof(GeometryNames))]
    public void Write_ReturnsTheBytesOfTheLibraryWriter(string name)
    {
        var geometry = Geometries[name];

        new GeometryWkbWriter().Write(geometry).Should().Equal(new WKBWriter().Write(geometry));
        new GeometryWkbWriter { WritesZ = true }.Write(geometry)
            .Should().Equal(new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true).Write(geometry));
        new GeometryWkbWriter { WritesM = true }.Write(geometry)
            .Should().Equal(new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: true).Write(geometry));
        new GeometryWkbWriter { EmbedsSrid = true, WritesZ = true, WritesM = true }.Write(geometry)
            .Should().Equal(new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: true, emitM: true).Write(geometry));
    }

    [UnitTest]
    public void Write_AfterItsSettingsChange_ReturnsTheBytesOfTheLibraryWriter()
    {
        var polygon = PolygonWithHoles(150);

        new GeometryWkbWriter { Strict = false, HandleOrdinates = Ordinates.XYZ }.Write(polygon)
            .Should().Equal(new WKBWriter { Strict = false, HandleOrdinates = Ordinates.XYZ }.Write(polygon));
    }

    [UnitTest]
    public void Write_LargePolygonWithMismatchedSridAndBigEndian_MatchesLibraryWriter()
    {
        var polygon = (Polygon)WithSrid(PolygonWithHoles(150), 3857);

        new GeometryWkbWriter(ByteOrder.BigEndian) { EmbedsSrid = true, WritesZ = true }.Write(polygon)
            .Should().Equal(new WKBWriter(ByteOrder.BigEndian, handleSRID: true, emitZ: true).Write(polygon));
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(150)]
    public void Write_ToAStream_WritesTheSameBytesAndClosesIt(int holes)
    {
        var polygon = PolygonWithHoles(holes);
        var stream = new MemoryStream();

        new GeometryWkbWriter().Write(polygon, stream);

        stream.ToArray().Should().Equal(new WKBWriter().Write(polygon));
        stream.CanWrite.Should().BeFalse();
    }

    [UnitTest]
    public void Write_LargePolygon_RoundTrips()
    {
        var polygon = PolygonWithHoles(20_000);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var wkb = new GeometryWkbWriter().Write(polygon);

        (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(20L * wkb.Length);
        new WKBReader().Read(wkb).EqualsExact(polygon).Should().BeTrue();
    }

    private static Polygon PolygonWithHoles(int holes)
    {
        var size = holes + 1;
        return Factory.CreatePolygon(
            Ring([new(0, 0), new(0, 3), new(size * 2, 3), new(size * 2, 0)]),
            Enumerable.Range(0, holes).Select(i => Ring([new((i * 2) + 1, 1, i), new((i * 2) + 2, 1, i), new((i * 2) + 1, 2, i)])).ToArray());
    }

    private static LinearRing[] EmptyRings(int count) => Enumerable.Range(0, count).Select(_ => Factory.CreateLinearRing()).ToArray();

    private static Point Point(int srid) => (Point)WithSrid(Factory.CreatePoint(new Coordinate(1, 2)), srid);

    private static LinearRing Ring(CoordinateZ[] corners) => Factory.CreateLinearRing([.. corners, corners[0]]);

    private static Geometry WithSrid(Geometry geometry, int srid)
    {
        geometry.SRID = srid;
        return geometry;
    }
}
