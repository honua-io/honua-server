// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Simplify;

namespace Honua.Core.Tests.Geometries;

public sealed class LineSimplificationTests
{
    private const int LineVertices = 10_000;

    // The checks LineWithNoRemovableVertex needs: one for each vertex between the ends of
    // every section, so 9,998, then 9,997, down to 1. That is just under the generalize limit.
    private const long ChecksPerLine = (LineVertices - 1L) * (LineVertices - 2) / 2;

    [UnitTheory]
    [InlineData("POINT (1 2)")]
    [InlineData("LINESTRING EMPTY")]
    [InlineData("LINESTRING (0 0, 1 0.1, 2 -0.1, 3 5, 4 6, 5 7, 6 8.1, 7 9)")]
    [InlineData("LINESTRING (0 0, 5 0.1, 10 0, 10 10, 0 10, 0 0)")]
    [InlineData("LINESTRING Z (0 0 1, 1 0.1 2, 2 0 3, 3 9 4)")]
    [InlineData("POLYGON ((5 0, 10 0, 10 10, 0 10, 0 0, 5 0), (2 2, 2.1 2, 2.1 2.1, 2 2))")]
    [InlineData("POLYGON ((0 0, 0.1 0, 0.1 0.1, 0 0))")]
    [InlineData("POLYGON ((0 0, 10 0, 5 0.4, 10 10, 0 10, 5 0.2, 0 0))")]
    [InlineData("MULTIPOLYGON (((0 0, 5 0.1, 10 0, 10 10, 0 10, 0 0)), ((20 20, 30 20, 30 30, 20 20)))")]
    [InlineData("GEOMETRYCOLLECTION (POINT (1 1), LINESTRING (0 0, 1 0.1, 2 0), POLYGON ((0 0, 5 0.1, 10 0, 10 10, 0 0)))")]
    public void Simplify_EachGeometryType_MatchesTheLibrary(string wkt)
        => AssertMatchesTheLibrary(new WKTReader().Read(wkt), 0.5);

    [UnitTest]
    public void Simplify_RandomLinesAndRings_MatchTheLibrary()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 200; round++)
        {
            var walk = RandomWalk(random, 5 + random.Next(200));
            AssertMatchesTheLibrary(new LineString(walk), random.NextDouble() * 3);
            AssertMatchesTheLibrary(new Polygon(new LinearRing([.. walk, walk[0].Copy()])), random.NextDouble() * 3);
        }
    }

    [UnitTest]
    public void Simplify_WorkEqualToTheBudgetOnASmallThreadStack_KeepsEveryVertex()
    {
        var line = LineWithNoRemovableVertex();

        SmallStackThread.Run(() => LineSimplification.Simplify(line, 0.000001, Budget(ChecksPerLine)))
            .NumPoints.Should().Be(line.NumPoints);
    }

    [UnitTest]
    public void Simplify_OneCheckMoreThanTheBudget_IsRefused()
    {
        var simplify = () => LineSimplification.Simplify(LineWithNoRemovableVertex(), 0.000001, Budget(ChecksPerLine - 1));

        simplify.Should().Throw<LineSimplificationLimitException>();
    }

    [UnitTest]
    public void Simplify_SeveralGeometries_ShareOneBudget()
    {
        var budget = Budget(ChecksPerLine);
        LineSimplification.Simplify(LineWithNoRemovableVertex(), 0.000001, budget);

        var simplifyAnother = () => LineSimplification.Simplify(LineWithNoRemovableVertex(), 0.000001, budget);

        simplifyAnother.Should().Throw<LineSimplificationLimitException>();
    }

    [UnitTest]
    public void Simplify_CancelledRequest_Stops()
    {
        var simplify = () => LineSimplification.Simplify(
            LineWithNoRemovableVertex(), 0.000001, new LineSimplificationBudget(long.MaxValue, new CancellationToken(canceled: true)));

        simplify.Should().Throw<OperationCanceledException>();
    }

    private static void AssertMatchesTheLibrary(Geometry geometry, double tolerance)
    {
        var expected = DouglasPeuckerSimplifier.Simplify(geometry, tolerance);

        var simplified = LineSimplification.Simplify(geometry, tolerance, Unlimited());

        simplified.AsText().Should().Be(expected.AsText());
        simplified.EqualsExact(expected).Should().BeTrue();
    }

    private static LineSimplificationBudget Unlimited() => Budget(long.MaxValue);

    private static LineSimplificationBudget Budget(long distanceChecks) => new(distanceChecks, CancellationToken.None);

    private static LineString LineWithNoRemovableVertex()
        => new(Enumerable.Range(0, LineVertices).Select(i => new Coordinate(i, i % 2 == 0 ? i : -i)).ToArray());

    private static Coordinate[] RandomWalk(Random random, int vertices)
    {
        var walk = new Coordinate[vertices];
        walk[0] = new Coordinate(0, 0);
        for (var i = 1; i < vertices; i++)
        {
            walk[i] = new Coordinate(walk[i - 1].X + random.NextDouble() * 4 - 1, walk[i - 1].Y + random.NextDouble() * 4 - 2);
        }

        return walk;
    }
}
