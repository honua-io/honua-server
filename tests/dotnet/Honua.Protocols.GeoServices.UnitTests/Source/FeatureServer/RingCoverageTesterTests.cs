// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.GeometryService)]
public sealed class RingCoverageTesterTests
{
    private const string Square = "POLYGON((0 0,0 10,10 10,10 0,0 0))";
    private const string Notched = "POLYGON((0 0,0 10,10 10,10 6,4 5,10 4,10 0,0 0))";

    [UnitTheory]
    [InlineData(Square, "POLYGON((2 2,2 4,4 4,4 2,2 2))")]
    [InlineData(Square, "POLYGON((0 0,0 4,4 4,4 0,0 0))")]
    [InlineData(Square, Square)]
    [InlineData(Square, "POLYGON((0 5,2 6,2 4,0 5))")]
    [InlineData(Square, "POLYGON((0 0,2 4,4 2,0 0))")]
    [InlineData(Notched, "POLYGON((4 5,2 4,2 6,4 5))")]
    [InlineData(Notched, "POLYGON((0 2,0 8,4 8,4 2,0 2))")]
    [Operation(Operations.Simplify)]
    public void Covers_RingInside_IsTrue(string shell, string ring) => Covers(shell, ring).Should().BeTrue();

    [UnitTheory]
    [InlineData(Square, "POLYGON((20 2,20 4,22 4,22 2,20 2))")]
    [InlineData(Square, "POLYGON((5 5,5 15,15 15,15 5,5 5))")]
    [InlineData(Notched, "POLYGON((10 4,10 3,2 3,2 8,10 8,10 6,10 4))")]
    [InlineData(Square, "POLYGON((0 2,0 8,-4 8,-4 2,0 2))")]
    [InlineData(Square, "POLYGON((0 5,-2 6,-2 4,0 5))")]
    [InlineData(Notched, "POLYGON((4 5,8 5.5,8 4.5,4 5))")]
    [InlineData("POLYGON((2 2,2 4,4 4,4 2,2 2))", Square)]
    [Operation(Operations.Simplify)]
    public void Covers_RingThatLeavesTheShell_IsFalse(string shell, string ring) => Covers(shell, ring).Should().BeFalse();

    [UnitTest]
    [Operation(Operations.Simplify)]
    public void Covers_PastTheSharedWorkLimit_IsRefused()
    {
        var tester = new RingCoverageTester(workLimit: 50);
        var shell = Prepare(Square);
        var ring = Read("POLYGON((2 2,2 4,4 4,4 2,2 2))");

        tester.Covers(shell, ring).Should().BeTrue();
        var act = () => Enumerable.Range(0, 100).Count(_ => tester.Covers(shell, ring));

        act.Should().Throw<ArgumentException>().WithMessage("*complexity limit*");
    }

    [UnitTest]
    [Operation(Operations.Simplify)]
    public void Covers_RingsThatTouchAtManyPoints_IsTrue()
    {
        var staircase = Staircase(steps: 10_000);

        new RingCoverageTester(RingCoverageTester.DefaultWorkLimit).Covers(new IndexedShell(staircase), staircase).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Simplify)]
    public void Covers_RingsThatTouchAtTooManyPoints_IsRefused()
    {
        var staircase = Staircase(steps: 25_000);

        var act = () => new RingCoverageTester(RingCoverageTester.DefaultWorkLimit).Covers(new IndexedShell(staircase), staircase);

        act.Should().Throw<ArgumentException>().WithMessage("*complexity limit*");
    }

    [UnitTest]
    [Operation(Operations.Simplify)]
    public void Covers_RingsThatTouchAtManyPointsWithOneHashCode_IsRefused()
    {
        var ring = RingWithOneHashCode(vertices: 5_000);

        var act = () => new RingCoverageTester(RingCoverageTester.DefaultWorkLimit).Covers(new IndexedShell(ring), ring);

        act.Should().Throw<ArgumentException>().WithMessage("*complexity limit*");
    }

    // The hash code of a coordinate is 37 times that of X plus that of Y, up to a constant.
    private static Polygon RingWithOneHashCode(int vertices)
    {
        var points = Enumerable.Range(0, vertices)
            .Select(i => new Coordinate(DoubleWithHighBits(0x40F00000 + i), DoubleWithHighBits(0x41300000 - (37 * i))))
            .ToArray();
        points.Select(point => point.GetHashCode()).Distinct().Should().ContainSingle();
        return new GeometryFactory().CreatePolygon([.. points, new(0, 0), points[0]]);
    }

    private static double DoubleWithHighBits(int bits) => BitConverter.Int64BitsToDouble((long)bits << 32);

    private static Polygon Staircase(int steps)
    {
        var corners = Enumerable.Range(0, steps).SelectMany(i => new Coordinate[] { new(i, i), new(i, i + 1) });
        return new GeometryFactory().CreatePolygon([.. corners, new(steps, steps), new(steps, 0), new(0, 0)]);
    }

    private static bool Covers(string shell, string ring)
        => new RingCoverageTester(RingCoverageTester.DefaultWorkLimit).Covers(Prepare(shell), Read(ring));

    private static IndexedShell Prepare(string wkt) => new(Read(wkt));

    private static Polygon Read(string wkt) => (Polygon)new WKTReader().Read(wkt);
}
