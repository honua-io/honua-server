// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Geometries;

public sealed class GeometryDistanceTests
{
    private const long RequestComparisons = 200_000_000;

    [UnitTheory]
    [InlineData("POINT (0 0)", "POINT (3 4)")]
    [InlineData("POINT (5 5)", "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0))")]
    [InlineData("POINT (5 5)", "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (3 3, 8 3, 8 8, 3 8, 3 3))")]
    [InlineData("POLYGON ((1 1, 2 1, 2 2, 1 1))", "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0))")]
    [InlineData("LINESTRING (0 0, 10 0)", "LINESTRING (5 -5, 5 5)")]
    [InlineData("LINESTRING (0 0, 10 0)", "LINESTRING (0 3, 10 1)")]
    [InlineData("MULTIPOINT ((20 20), (12 5))", "MULTIPOLYGON (((0 0, 10 0, 10 10, 0 0)), ((30 30, 40 30, 40 40, 30 30)))")]
    [InlineData("GEOMETRYCOLLECTION (POINT (1 1), LINESTRING (5 5, 6 6))", "POINT (6 7)")]
    [InlineData("LINESTRING EMPTY", "POINT (6 7)")]
    [InlineData("GEOMETRYCOLLECTION (POINT EMPTY, POINT (1 1))", "POINT (6 7)")]
    public void Between_FixedShapes_MatchesTheLibrary(string first, string second)
    {
        var reader = new WKTReader();

        AssertMatchesTheLibrary(reader.Read(first), reader.Read(second));
    }

    [UnitTest]
    public void Between_RandomShapes_MatchesTheLibrary()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 300; round++)
        {
            var shapes = Enumerable.Range(0, 2)
                .Select(_ => RandomShape(random, 3 + random.Next(60), new Coordinate(random.Next(80), random.Next(80))))
                .ToArray();
            AssertMatchesTheLibrary(shapes[0], shapes[1]);
        }
    }

    [UnitTest]
    public void Between_TwoDetailedLines_FitsTheRequestBudget()
    {
        const int vertices = 50_000;

        GeometryDistance.Between(Zigzag(vertices, 0), Zigzag(vertices, 1.5), Budget(RequestComparisons))
            .Should().BeApproximately(1.5 / Math.Sqrt(2), 1e-9);
    }

    [UnitTest]
    public void Between_MoreWorkThanTheBudget_IsRefused()
    {
        // Every point is inside the envelope of the area, so each is compared with its whole boundary.
        const int vertices = 20_000;
        var area = new Polygon(new LinearRing([.. Circle(vertices, 1).Coordinates, new Coordinate(1, 0)]));
        var points = new MultiPoint([.. Enumerable.Range(0, vertices).Select(static i => new Point(0.9, 0.9 + (i * 1e-7)))]);
        var measure = () => GeometryDistance.Between(area, points, Budget(RequestComparisons));

        measure.Should().Throw<GeometryWorkLimitException>().WithMessage("*200000000 comparisons*");
    }

    [UnitTest]
    public void Between_LinesAsFarApartEverywhere_AreRefused()
    {
        const int vertices = 20_000;
        var measure = () => GeometryDistance.Between(Circle(vertices, 1e-9), Circle(vertices, 1), Budget(RequestComparisons));

        measure.Should().Throw<GeometryWorkLimitException>().WithMessage("*200000000 comparisons*");
    }

    [UnitTest]
    public void Between_CancelledRequest_Stops()
    {
        var measure = () => GeometryDistance.Between(
            Zigzag(100, 0), Zigzag(100, 1.5), new GeometryWorkBudget(long.MaxValue, new CancellationToken(canceled: true)));

        measure.Should().Throw<OperationCanceledException>();
    }

    private static void AssertMatchesTheLibrary(Geometry first, Geometry second)
        => GeometryDistance.Between(first, second, Budget(long.MaxValue)).Should().Be(first.Distance(second));

    private static GeometryWorkBudget Budget(long comparisons) => new(comparisons, CancellationToken.None);

    private static LineString Zigzag(int vertices, double y)
        => new([.. Enumerable.Range(0, vertices).Select(i => new Coordinate(i, y + (i % 2)))]);

    private static LineString Circle(int vertices, double radius)
        => new([.. Enumerable.Range(0, vertices).Select(i => new Coordinate(
            radius * Math.Cos(2 * Math.PI * i / vertices), radius * Math.Sin(2 * Math.PI * i / vertices)))]);

    private static Geometry RandomShape(Random random, int vertices, Coordinate centre)
    {
        var points = Enumerable.Range(0, vertices).Select(i =>
        {
            var angle = 2 * Math.PI * i / vertices;
            var radius = 5 + (random.NextDouble() * 15);
            return new Coordinate(centre.X + (radius * Math.Cos(angle)), centre.Y + (radius * Math.Sin(angle)));
        }).ToList();
        return random.Next(3) switch
        {
            0 => new MultiPoint([.. points.Select(static point => new Point(point))]),
            1 => new LineString([.. points]),
            _ => new Polygon(new LinearRing([.. points, points[0].Copy()]))
        };
    }
}
