// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
public sealed class GeometryEditOperationsTests
{
    private static readonly GeometryFactory Factory = new();

    [UnitTest]
    [Operation(Operations.Reshape)]
    public void Reshape_OutwardPolygon_UnionsLobe()
    {
        var target = Square();
        var reshaper = Line((1, 0), (2, 0.5), (1, 1));

        var reshaped = GeometryServiceHandler.ReshapeGeometry(target, reshaper);

        reshaped.Area.Should().BeApproximately(1.5, 1e-9);
        reshaped.Covers(Factory.CreatePoint(new Coordinate(1.25, 0.5))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Reshape)]
    public void Reshape_InwardPolygon_DropsLargerFace()
    {
        // Longer boundary (the three sides, length 3) encloses 0.25. The short bottom
        // edge encloses 0.75 with the reshaper. Largest-face selection would keep 0.75.
        var target = Square();
        const double inset = 0.75 / 0.875;
        var reshaper = Line((0, 0), (0.125, inset), (0.875, inset), (1, 0));

        var reshaped = GeometryServiceHandler.ReshapeGeometry(target, reshaper);

        reshaped.Area.Should().BeApproximately(0.25, 1e-9);
        reshaped.Contains(Factory.CreatePoint(new Coordinate(0.5, 0.95))).Should().BeTrue();
        reshaped.Contains(Factory.CreatePoint(new Coordinate(0.5, 0.1))).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Reshape)]
    public void Reshape_Polyline_KeepsSectionsOutsideCrossings()
    {
        var target = Line((0, 0), (10, 0));
        var reshaper = Line((3, 0), (3, 2), (7, 2), (7, 0));

        var reshaped = GeometryServiceHandler.ReshapeGeometry(target, reshaper);

        reshaped.Length.Should().BeApproximately(14, 1e-9);
        reshaped.Coordinates[0].X.Should().BeApproximately(0, 1e-9);
        reshaped.Coordinates[0].Y.Should().BeApproximately(0, 1e-9);
        reshaped.Coordinates[^1].X.Should().BeApproximately(10, 1e-9);
        reshaped.Coordinates[^1].Y.Should().BeApproximately(0, 1e-9);
        reshaped.Covers(Factory.CreatePoint(new Coordinate(3, 2))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Reshape)]
    public void Reshape_PolylineWithOneCrossing_ReturnsTarget()
    {
        var target = Line((0, 0), (10, 0));
        var reshaper = Line((3, 0), (3, 2));

        var reshaped = GeometryServiceHandler.ReshapeGeometry(target, reshaper);

        reshaped.Coordinates.Should().Equal(target.Coordinates);
    }

    [UnitTest]
    [Operation(Operations.Reshape)]
    public void Reshape_NewBoundaryCrossingHole_KeepsUncoveredPartOfHoleOpen()
    {
        var shell = Ring((0, 0), (0, 10), (10, 10), (10, 0), (0, 0));
        var hole = Ring((4, 4), (6, 4), (6, 6), (4, 6), (4, 4));
        var target = Factory.CreatePolygon(shell, [hole]);
        var reshaper = Line((-1, 5), (11, 5));

        var reshaped = GeometryServiceHandler.ReshapeGeometry(target, reshaper);

        reshaped.IsValid.Should().BeTrue();
        reshaped.Area.Should().BeApproximately(48, 1e-9);
        reshaped.Intersection(Factory.CreatePolygon(hole)).Area.Should().BeApproximately(0, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_PolygonByCutterEndingOnBoundary_ReturnsTwoHalves()
    {
        var target = Factory.CreatePolygon(Ring((0, 0), (0, 10), (10, 10), (10, 0), (0, 0)));
        var cutter = Line((0, 5), (10, 5));

        var pieces = GeometryServiceHandler.CutGeometry(target, cutter);

        pieces.Should().HaveCount(2);
        pieces.Should().OnlyContain(piece => Math.Abs(piece.Area - 50) < 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_PolygonByCutterTouchingBoundaryOnly_ReturnsNoPieces()
    {
        var target = Factory.CreatePolygon(Ring((0, 0), (0, 10), (10, 10), (10, 0), (0, 0)));
        var cutter = Line((-5, 0), (15, 0));

        GeometryServiceHandler.CutGeometry(target, cutter).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_MultiPolygonByCutterAlongSharedBottomEdge_ReturnsNoPieces()
    {
        var cutter = Line((-5, 0), (35, 0));

        GeometryServiceHandler.CutGeometry(TwoSquares(), cutter).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_MultiPolygonByCutterInsideOnePart_ReturnsNoPieces()
    {
        var cutter = Line((2, 5), (8, 5));

        GeometryServiceHandler.CutGeometry(TwoSquares(), cutter).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_MultiPolygonByCutterTouchingOnePartFromOutside_ReturnsNoPieces()
    {
        var cutter = Line((10, 5), (15, 5));

        GeometryServiceHandler.CutGeometry(TwoSquares(), cutter).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_MultiPolygonByCutterDividingOnePart_ReturnsBothHalvesAndTheOtherPart()
    {
        var cutter = Line((0, 5), (10, 5));

        var pieces = GeometryServiceHandler.CutGeometry(TwoSquares(), cutter);

        pieces.Select(piece => piece.Area).Should().BeEquivalentTo([50d, 50d, 100d]);
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_TrimLineOrientedNorth_KeepsWestPart()
    {
        var line = Line((0, 0), (10, 0));
        var trim = Line((3, -2), (3, 2));

        var trimmed = GeometryServiceHandler.TrimOrExtend(line, trim);

        trimmed.Coordinates[0].X.Should().BeApproximately(0, 1e-9);
        trimmed.Coordinates[^1].X.Should().BeApproximately(3, 1e-9);
        trimmed.Coordinates[^1].Y.Should().BeApproximately(0, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_TrimLineOrientedSouth_KeepsEastPart()
    {
        var line = Line((0, 0), (10, 0));
        var trim = Line((3, 2), (3, -2));

        var trimmed = GeometryServiceHandler.TrimOrExtend(line, trim);

        trimmed.Coordinates[0].X.Should().BeApproximately(3, 1e-9);
        trimmed.Coordinates[0].Y.Should().BeApproximately(0, 1e-9);
        trimmed.Coordinates[^1].X.Should().BeApproximately(10, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_DisjointTrimLine_ExtendsEndToLine()
    {
        var line = Line((0, 0), (2, 0));
        var trim = Line((5, -2), (5, 2));

        var extended = GeometryServiceHandler.TrimOrExtend(line, trim);

        extended.Coordinates[^1].X.Should().BeApproximately(5, 1e-9);
        extended.Coordinates[^1].Y.Should().BeApproximately(0, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_MultipartPolylineCrossingTrimLine_TrimsEachPathSeparately()
    {
        var polyline = Factory.CreateMultiLineString([Line((0, 0), (10, 0)), Line((0, 5), (10, 5))]);
        var trim = Line((3, -9), (3, 9));

        var trimmed = GeometryServiceHandler.TrimOrExtend(polyline, trim);

        trimmed.Should().BeOfType<MultiLineString>();
        trimmed.EqualsTopologically(Factory.CreateMultiLineString([Line((0, 0), (3, 0)), Line((0, 5), (3, 5))]))
            .Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_MultipartPolylineDisjointFromTrimLine_ExtendsEachPathSeparately()
    {
        var polyline = Factory.CreateMultiLineString([Line((0, 0), (2, 0)), Line((0, 5), (2, 5))]);
        var trim = Line((5, -9), (5, 9));

        var extended = GeometryServiceHandler.TrimOrExtend(polyline, trim);

        extended.Should().BeOfType<MultiLineString>();
        extended.EqualsTopologically(Factory.CreateMultiLineString([Line((0, 0), (5, 0)), Line((0, 5), (5, 5))]))
            .Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_TrimLineBehindTheStart_ExtendsTheStart()
    {
        var extended = GeometryServiceHandler.TrimOrExtend(Line((0, 0), (2, 0)), Line((-5, -2), (-5, 2)));

        extended.EqualsExact(Line((-5, 0), (0, 0), (2, 0))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_TrimLineAroundThePath_ExtendsBothEndsToTheNearestPoint()
    {
        var around = Line((-5, -5), (-5, 5), (-9, 5), (-9, -9), (9, -9), (9, 5), (6, 5), (6, -5));

        var extended = GeometryServiceHandler.TrimOrExtend(Line((0, 0), (2, 0)), around);

        extended.EqualsExact(Line((-5, 0), (0, 0), (2, 0), (6, 0))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_TrimLineOutOfReach_ReturnsAnEmptyPolyline()
        => GeometryServiceHandler.TrimOrExtend(Line((0, 1), (0, 2)), Line((3, 5), (9, 5))).IsEmpty.Should().BeTrue();

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_PolylineTouchingTheRemovedSide_ReturnsAnEmptyPolyline()
        => GeometryServiceHandler.TrimOrExtend(Line((4, 0), (8, 0)), Line((4, -2), (4, 2))).IsEmpty.Should().BeTrue();

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_PolylineTouchingTheKeptSide_ReturnsAnEmptyPolyline()
        => GeometryServiceHandler.TrimOrExtend(Line((0, 0), (4, 0)), Line((4, -2), (4, 2))).IsEmpty.Should().BeTrue();

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_RepeatedLastVertex_StillExtendsTheEnd()
        => GeometryServiceHandler.TrimOrExtend(Line((0, 0), (2, 0), (2, 0)), Line((5, -2), (5, 2)))
            .Coordinates[^1].X.Should().Be(5);

    [UnitTest]
    [Operation(Operations.TrimExtend)]
    public void TrimExtend_OnePathOutOfReach_KeepsItNextToTheExtendedPath()
    {
        var polyline = Factory.CreateMultiLineString([Line((0, 0), (2, 0)), Line((0, 50), (2, 50))]);

        var extended = GeometryServiceHandler.TrimOrExtend(polyline, Line((5, -9), (5, 9)));

        extended.EqualsExact(Factory.CreateMultiLineString([Line((0, 0), (2, 0), (5, 0)), Line((0, 50), (2, 50))])).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_SelfCrossingPolyline_IsSplitOnlyByTheCutter()
    {
        var loop = Line((0, 0), (10, 0), (10, 10), (5, 10), (5, -10));

        var pieces = GeometryServiceHandler.CutGeometry(loop, Line((2, -1), (2, 1)));

        pieces.Should().HaveCount(2);
        pieces[0].EqualsExact(Line((0, 0), (2, 0))).Should().BeTrue();
        pieces[1].EqualsExact(Line((2, 0), (10, 0), (10, 10), (5, 10), (5, -10))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_PathsCrossingEachOther_AreSplitOnlyByTheCutter()
    {
        var paths = Factory.CreateMultiLineString([Line((0, 0), (10, 0)), Line((5, -5), (5, 5))]);

        var pieces = GeometryServiceHandler.CutGeometry(paths, Line((2, -1), (2, 1)));

        pieces.Select(piece => piece.Length).Should().BeEquivalentTo([2d, 8d, 10d]);
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_ClosedPolyline_DoesNotSplitAtItsStart()
    {
        var closed = Line((0, 0), (0, 10), (10, 10), (10, 0), (0, 0));

        var pieces = GeometryServiceHandler.CutGeometry(closed, Line((-1, 5), (11, 5)));

        pieces.Select(piece => piece.Length).Should().BeEquivalentTo([20d, 20d]);
    }

    [UnitTest]
    [Operation(Operations.Cut)]
    public void Cut_CrossingRoundedOffAVertex_LeavesNoSliver()
    {
        var target = Line((0, 0), (0.1, 0.3), (1, 0.3));

        var pieces = GeometryServiceHandler.CutGeometry(target, Line((0.1 + 1e-13, 0), (0.1 + 1e-13, 1)));

        pieces.Should().HaveCount(2).And.OnlyContain(piece => piece.Length > 0.1);
    }

    private static Polygon Square()
        => Factory.CreatePolygon(
        [
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(1, 1),
            new Coordinate(0, 1),
            new Coordinate(0, 0),
        ]);

    private static MultiPolygon TwoSquares()
        => Factory.CreateMultiPolygon(
        [
            Factory.CreatePolygon(Ring((0, 0), (0, 10), (10, 10), (10, 0), (0, 0))),
            Factory.CreatePolygon(Ring((20, 0), (20, 10), (30, 10), (30, 0), (20, 0))),
        ]);

    private static LinearRing Ring(params (double X, double Y)[] coordinates)
        => Factory.CreateLinearRing(coordinates.Select(coordinate => new Coordinate(coordinate.X, coordinate.Y)).ToArray());

    private static LineString Line(params (double X, double Y)[] coordinates)
        => Factory.CreateLineString(coordinates.Select(coordinate => new Coordinate(coordinate.X, coordinate.Y)).ToArray());
}
