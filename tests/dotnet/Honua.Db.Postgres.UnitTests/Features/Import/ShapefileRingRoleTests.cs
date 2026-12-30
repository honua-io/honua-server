// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// Shapefile rings carry their role only in their orientation: clockwise rings are shells, counter-clockwise rings
// are holes, in any order. Each case is a valid polygon and must be stored with every hole and island it holds.
[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileRingRoleTests
{
    public static TheoryData<RingOrderCase> ValidRingOrders => new()
    {
        new RingOrderCase("shell then hole", [Shell(0, 0, 10), Hole(3, 3, 4)], new ExpectedShape(1, 2, 84)),
        new RingOrderCase("hole then shell", [Hole(3, 3, 4), Shell(0, 0, 10)], new ExpectedShape(1, 2, 84)),
        new RingOrderCase("lake with island", [Shell(0, 0, 30), Hole(5, 5, 20), Shell(10, 10, 10)], new ExpectedShape(2, 3, 600)),
        new RingOrderCase("island with its own hole", [Shell(0, 0, 30), Hole(5, 5, 20), Shell(10, 10, 10), Hole(13, 13, 4)], new ExpectedShape(2, 4, 584)),
        new RingOrderCase("shells first, then the hole", [Shell(0, 0, 30), Shell(10, 10, 10), Hole(5, 5, 20)], new ExpectedShape(2, 3, 600)),
        new RingOrderCase("two parts, hole after both shells", [Shell(0, 0, 10), Shell(20, 0, 10), Hole(22, 2, 6)], new ExpectedShape(2, 3, 164)),
        new RingOrderCase("two parts, hole before its shell", [Shell(0, 0, 10), Hole(22, 2, 6), Shell(20, 0, 10)], new ExpectedShape(2, 3, 164)),
        new RingOrderCase("two parts, each hole after its shell", [Shell(0, 0, 10), Hole(2, 2, 6), Shell(20, 0, 10), Hole(22, 2, 6)], new ExpectedShape(2, 4, 128)),
        new RingOrderCase("two parts, shells first, holes reversed", [Shell(0, 0, 10), Shell(20, 0, 10), Hole(22, 2, 6), Hole(2, 2, 6)], new ExpectedShape(2, 4, 128)),
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(ValidRingOrders))]
    public async Task ReadShapefile_ValidPolygonInAnyRingOrder_KeepsEveryHoleAndIslandWithoutRepair(RingOrderCase ringCase)
    {
        var (ringOrder, rings, (polygons, ringCount, area)) = ringCase;
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(rings));
        shapefile.Rows.Add([ringOrder]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        feature.Should().NotBeOfType<RepairedSourceGeometryFeature>(ringOrder);
        var geometry = feature.Geometry!;
        geometry.IsValid.Should().BeTrue(ringOrder);
        geometry.NumGeometries.Should().Be(polygons, ringOrder);
        Enumerable.Range(0, geometry.NumGeometries)
            .Sum(index => ((Polygon)geometry.GetGeometryN(index)).NumInteriorRings + 1)
            .Should().Be(ringCount, ringOrder);
        geometry.Area.Should().BeApproximately(area, 1e-9, ringOrder);
    }

    public static TheoryData<RingOrderCase> InvertedRingOrders => new()
    {
        new RingOrderCase("inverted polygon with hole", [Hole(0, 0, 10), Shell(3, 3, 4)], new ExpectedShape(1, 2, 84)),
        new RingOrderCase("inverted lake with island", [Hole(0, 0, 30), Shell(5, 5, 20), Hole(10, 10, 10)], new ExpectedShape(2, 3, 600)),
        new RingOrderCase("inverted island with its own hole", [Hole(0, 0, 30), Shell(5, 5, 20), Hole(10, 10, 10), Shell(13, 13, 4)], new ExpectedShape(2, 4, 584)),
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(InvertedRingOrders))]
    public async Task ReadShapefile_AllRingsWrittenInOppositeDirection_KeepsIslandsAndHolesAsRepaired(RingOrderCase ringCase)
    {
        var (ringOrder, rings, (polygons, ringCount, area)) = ringCase;
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(rings));
        shapefile.Rows.Add([ringOrder]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        feature.Should().BeOfType<RepairedSourceGeometryFeature>(ringOrder);
        var geometry = feature.Geometry!;
        geometry.IsValid.Should().BeTrue(ringOrder);
        geometry.NumGeometries.Should().Be(polygons, ringOrder);
        Enumerable.Range(0, geometry.NumGeometries)
            .Sum(index => ((Polygon)geometry.GetGeometryN(index)).NumInteriorRings + 1)
            .Should().Be(ringCount, ringOrder);
        geometry.Area.Should().BeApproximately(area, 1e-9, ringOrder);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_CounterClockwiseRingTouchingAShellFromOutside_IsKeptAsItsOwnPart()
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord([Shell(0, 0, 10), Hole(10, 10, 5)]));
        shapefile.Rows.Add(["corner"]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        feature.Should().BeOfType<RepairedSourceGeometryFeature>();
        feature.Geometry!.IsValid.Should().BeTrue();
        feature.Geometry.Area.Should().BeApproximately(125, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_EveryRingShorterThanFourPoints_IsAnUnreadableRowWithAReason()
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord([(0, 0), (0, 10), (0, 0)]));
        shapefile.Rows.Add(["sliver"]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("fewer than 4 points");
    }

    public static TheoryData<string, (double X, double Y)[][]> NonFiniteRings => new()
    {
        { "finite shell, NaN hole", [Shell(0, 0, 10), WithBadPoint(Hole(3, 3, 4), double.NaN)] },
        { "NaN shell, finite hole", [WithBadPoint(Shell(0, 0, 10), double.NaN), Hole(3, 3, 4)] },
        { "two islands, one NaN", [Shell(0, 0, 10), WithBadPoint(Shell(20, 0, 10), double.NaN)] },
        { "infinite shell", [WithBadPoint(Shell(0, 0, 10), double.PositiveInfinity)] },
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(NonFiniteRings))]
    public async Task ReadShapefile_RingWithANonFiniteCoordinate_RejectsTheWholeRow(string shape, (double X, double Y)[][] rings)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(rings));
        shapefile.Rows.Add(["damaged"]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        var rejected = feature.Should().BeOfType<RejectedSourceRow>(shape).Subject;
        rejected.Category.Should().Be(ImportRowCategories.InvalidGeometry, shape);
        rejected.Reason.Should().Contain("NaN or infinite", shape);
    }

    public static TheoryData<string, (double X, double Y)[]> DamagedHoles => new()
    {
        { "NaN closing vertex", [(double.NaN, 3), (178, 3), (178, 7), (174, 7), (double.NaN, 3)] },
        { "NaN middle vertex", [(174, 3), (double.NaN, 3), (178, 7), (174, 7), (174, 3)] },
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(DamagedHoles))]
    public async Task ReadShapefile_AntimeridianShapeWithADamagedHole_RejectsThatRowAndReadsTheNext(string damage, (double X, double Y)[] hole)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord([[(170, 0), (170, 10), (-170, 10), (-170, 0), (170, 0)], hole]));
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord([Shell(0, 0, 10)]));
        shapefile.Rows.Add(["damaged"]);
        shapefile.Rows.Add(["sound"]);

        var features = await shapefile.ReadFeaturesAsync(sourceSrid: 4326);

        features.Should().HaveCount(2, damage);
        features[0].Should().BeOfType<RejectedSourceRow>(damage).Which.Category.Should().Be(ImportRowCategories.InvalidGeometry, damage);
        features[1].Geometry!.Area.Should().BeApproximately(100, 1e-9, damage);
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void Normalize_SelfIntersectingShapeWithAnInfiniteZOrM_RejectsTheWholeRow(double z, double m)
    {
        Coordinate[] bowtie =
        [
            new CoordinateZM(0, 0, z, m), new CoordinateZM(10, 10, 0, 0), new CoordinateZM(10, 0, 0, 0),
            new CoordinateZM(0, 10, 0, 0), new CoordinateZM(0, 0, z, m)
        ];
        var read = new NetTopologySuite.Features.Feature(new GeometryFactory().CreatePolygon(bowtie), new NetTopologySuite.Features.AttributesTable());
        Coordinate[] ringWithoutZm = [.. bowtie.Select(point => new Coordinate(point.X, point.Y))];

        var feature = ShapefilePolygons.Normalize(read, () => [ringWithoutZm]);

        feature.Should().BeOfType<RejectedSourceRow>().Which.Category.Should().Be(ImportRowCategories.InvalidGeometry);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_LakeWithIslandInEveryRingOrder_MatchesTheGeoJsonReading()
    {
        const string lakeWithIsland = """
            {"type":"FeatureCollection","features":[{"type":"Feature","properties":{},"geometry":{"type":"MultiPolygon",
            "coordinates":[[[[0,0],[30,0],[30,30],[0,30],[0,0]],[[5,5],[5,25],[25,25],[25,5],[5,5]]],
            [[[10,10],[20,10],[20,20],[10,20],[10,10]]]]}}]}
            """;
        using var geoJson = new MemoryStream(Encoding.UTF8.GetBytes(lakeWithIsland));
        var expected = await new StreamingGeoJsonReader().ReadFeaturesAsync(geoJson).SingleAsync();
        (double X, double Y)[][][] ringOrders =
        [
            [Shell(0, 0, 30), Hole(5, 5, 20), Shell(10, 10, 10)],
            [Shell(0, 0, 30), Shell(10, 10, 10), Hole(5, 5, 20)],
            [Hole(5, 5, 20), Shell(10, 10, 10), Shell(0, 0, 30)],
        ];

        foreach (var rings in ringOrders)
        {
            var shapefile = new ShapefileTestFiles { ShapeType = 5 };
            shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(rings));
            shapefile.Rows.Add(["lake"]);

            var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

            feature.Geometry!.EqualsTopologically(expected.Geometry).Should().BeTrue();
        }
    }

    public sealed record ExpectedShape(int Polygons, int RingCount, double Area);

    public sealed record RingOrderCase(string Name, (double X, double Y)[][] Rings, ExpectedShape Expected)
    {
        public override string ToString() => Name;
    }

    private static (double X, double Y)[] Shell(double x, double y, double size)
        => [(x, y), (x, y + size), (x + size, y + size), (x + size, y), (x, y)];

    private static (double X, double Y)[] WithBadPoint((double X, double Y)[] ring, double bad)
        => [ring[0], (bad, ring[1].Y), .. ring[2..]];

    private static (double X, double Y)[] Hole(double x, double y, double size)
        => [.. Shell(x, y, size).Reverse()];
}
