// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Queries.Filters.Fes20;

public sealed class Fes20CurveAndSurfaceTests
{
    [UnitTheory]
    [InlineData("""
        <gml:Curve srsName="EPSG:3857"><gml:segments>
          <gml:LineStringSegment><gml:posList>0 0 1 0</gml:posList></gml:LineStringSegment>
          <gml:LineStringSegment><gml:posList>1 0 1 1</gml:posList></gml:LineStringSegment>
        </gml:segments></gml:Curve>
        """, "LINESTRING(0 0,1 0,1 1)")]
    [InlineData("""
        <gml:MultiCurve srsName="EPSG:3857"><gml:curveMember><gml:Curve><gml:segments>
          <gml:LineStringSegment><gml:posList>0 0 1 0</gml:posList></gml:LineStringSegment>
          <gml:LineStringSegment><gml:pos>1 0</gml:pos><gml:pos>1 1</gml:pos></gml:LineStringSegment>
        </gml:segments></gml:Curve></gml:curveMember></gml:MultiCurve>
        """, "MULTILINESTRING((0 0,1 0,1 1))")]
    [InlineData("""
        <gml:Surface srsName="EPSG:3857"><gml:patches>
          <gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>
          <gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>1 0 2 0 2 1 1 1 1 0</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>
        </gml:patches></gml:Surface>
        """, "POLYGON((0 0,2 0,2 1,0 1,0 0))")]
    [InlineData("""
        <gml:MultiSurface srsName="EPSG:3857">
          <gml:surfaceMember><gml:Surface><gml:patches>
            <gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>
            <gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>1 0 2 0 2 1 1 1 1 0</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>
          </gml:patches></gml:Surface></gml:surfaceMember>
          <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>5 0 6 0 6 1 5 1 5 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
        </gml:MultiSurface>
        """, "MULTIPOLYGON(((0 0,2 0,2 1,0 1,0 0)),((5 0,6 0,6 1,5 1,5 0)))")]
    public void ParseFilter_GeometryOfSeveralSegmentsOrPatches_KeepsAllOfThem(string gml, string expected)
    {
        ParseOperand(gml).EqualsTopologically(new WKTReader().Read(expected)).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(300, "*patches meet*")]
    [InlineData(20, "*patches cross*")]
    public void ParseFilter_PatchesCrossingTooOften_ThrowsParseException(int teeth, string message)
    {
        var act = () => ParseOperand(CrossingPatches(teeth));

        act.Should().Throw<Fes20ParseException>().WithMessage(message);
    }

    [UnitTest]
    public void ParseFilter_ManySurfacesOfCrossingPatches_ShareOneBudget()
    {
        var surface = CrossingPatches(teeth: 4);
        static string Intersects(string gml) => $"<fes:Intersects><fes:ValueReference>geom</fes:ValueReference>{gml}</fes:Intersects>";
        var filter = "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"><fes:Or>"
            + string.Concat(Enumerable.Repeat(Intersects(surface), 40)) + "</fes:Or></fes:Filter>";

        ((Func<Geometry>)(() => ParseOperand(surface))).Should().NotThrow();
        ((Func<FilterExpression>)(() => Fes20Parser.ParseFilter(filter))).Should().Throw<Fes20ParseException>().WithMessage("*patches*");
    }

    [UnitTest]
    public void ParseFilter_CurveWithUnsupportedArcSegment_ThrowsReportableParseException()
    {
        const string arcCurve = """
            <gml:Curve srsName="EPSG:3857"><gml:segments>
              <gml:Arc><gml:posList>0 0 1 1 2 0</gml:posList></gml:Arc>
            </gml:segments></gml:Curve>
            """;

        var act = () => ParseOperand(arcCurve);

        act.Should().Throw<Fes20ParseException>()
            .Which.ClientReason.Should().NotBeNull()
            .And.Contain("Arc");
    }

    [UnitTest]
    public void ParseFilter_EnvelopeCornersSplitAcrossLines_ReadsBothOrdinates()
    {
        var envelope = ParseOperand("<gml:Envelope srsName=\"EPSG:3857\"><gml:lowerCorner>\n  -10.5\n  20.25</gml:lowerCorner><gml:upperCorner>\n  10.5\n  40.75</gml:upperCorner></gml:Envelope>");

        envelope.EnvelopeInternal.Should().Be(new Envelope(-10.5, 10.5, 20.25, 40.75));
    }

    private static string CrossingPatches(int teeth)
    {
        var comb = Enumerable.Range(0, teeth)
            .SelectMany(i => new[] { (X: (double)i, Y: 0d), (X: i + 0.25, Y: (double)teeth), (X: i + 0.5, Y: 0d) })
            .Concat([(X: teeth, Y: -1d), (X: 0d, Y: -1d), (X: 0d, Y: 0d)])
            .ToArray();
        var upright = string.Join(' ', comb.Select(point => $"{point.X} {point.Y}"));
        var lying = string.Join(' ', comb.Select(point => $"{point.Y} {point.X}"));
        return $"<gml:Surface srsName=\"EPSG:3857\"><gml:patches>{Patch(upright)}{Patch(lying)}</gml:patches></gml:Surface>";
    }

    private static string Patch(string posList)
        => $"<gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>{posList}</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>";

    private static Geometry ParseOperand(string gml)
    {
        var filter = Fes20Parser.ParseFilter($"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects><fes:ValueReference>geom</fes:ValueReference>{gml}</fes:Intersects>
            </fes:Filter>
            """);
        var operand = filter.Should().BeOfType<SpatialPredicate>().Which.Right.Should().BeOfType<GeometryLiteral>().Subject;
        return new WKBReader().Read(operand.Wkb);
    }
}
