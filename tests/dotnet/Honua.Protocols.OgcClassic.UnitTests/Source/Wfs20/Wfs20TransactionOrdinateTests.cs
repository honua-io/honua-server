// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20TransactionOrdinateTests
{
    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e400")]
    public void ParseTransactionGeometry_NonFiniteOrdinateInPos_IsRejected(string ordinate)
    {
        var act = () => Wfs20Handler.ParseTransactionGeometry(XElement.Parse($"""
            <gml:Point srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>{ordinate} 1</gml:pos>
            </gml:Point>
            """), 3857);

        act.Should().Throw<ArgumentException>().WithMessage($"*'{ordinate}'*");
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ParseTransactionGeometry_NonFiniteOrdinateInPosList_IsRejected(string ordinate)
    {
        var act = () => Wfs20Handler.ParseTransactionGeometry(XElement.Parse($"""
            <gml:LineString srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:posList>0 0 {ordinate} 1</gml:posList>
            </gml:LineString>
            """), 3857);

        act.Should().Throw<ArgumentException>().WithMessage($"*'{ordinate}'*");
    }

    [UnitTest]
    public void ParseTransactionGeometry_ExponentOrdinate_IsAccepted()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:Point srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>1.5e3 -2</gml:pos>
            </gml:Point>
            """), 3857);

        geometry.Coordinate.X.Should().Be(1500);
        geometry.Coordinate.Y.Should().Be(-2);
    }

    [UnitTest]
    public void ParseTransactionGeometry_UnclosedRing_IsStoredClosed()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:Polygon srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:exterior><gml:LinearRing><gml:posList>0 0 10 0 10 10 0 10</gml:posList></gml:LinearRing></gml:exterior>
            </gml:Polygon>
            """), 3857);

        geometry.EqualsExact(new WKTReader().Read("POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0))")).Should().BeTrue(
            "every edit protocol closes an unclosed ring the way applyEdits does");
    }

    [UnitTheory]
    [InlineData(" srsDimension=\"3\"")]
    [InlineData("")]
    public void ParseTransactionGeometry_PosWithHeight_KeepsZ(string srsDimension)
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse($"""
            <gml:Point srsName="urn:ogc:def:crs:EPSG::26910"{srsDimension} xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>550000 4180000 50</gml:pos>
            </gml:Point>
            """), 26910);

        geometry.Coordinate.Z.Should().Be(50);
    }

    [UnitTest]
    public void WriteTransactionWkb_GeometryWithZ_KeepsZ()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:LineString srsName="urn:ogc:def:crs:EPSG::26910" srsDimension="3" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:posList>550000 4180000 50 550100 4180100 70.25</gml:posList>
            </gml:LineString>
            """), 26910);

        var stored = new WKBReader().Read(Wfs20Handler.WriteTransactionWkb(geometry));

        stored.Coordinates.Select(static coordinate => coordinate.Z).Should().Equal(50, 70.25);
    }

    [UnitTest]
    public void WriteTransactionWkb_GeometryWithoutZ_StaysTwoDimensional()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:Point srsName="urn:ogc:def:crs:EPSG::26910" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>550000 4180000</gml:pos>
            </gml:Point>
            """), 26910);

        double.IsNaN(new WKBReader().Read(Wfs20Handler.WriteTransactionWkb(geometry)).Coordinate.Z).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("2", "10 20 99")]
    [InlineData("3", "10 20 30 40")]
    public void ParseTransactionGeometry_PosWithExcessOrdinatesForDeclaredSrsDimension_IsRejected(
        string srsDimension,
        string posText)
    {
        var act = () => Wfs20Handler.ParseTransactionGeometry(XElement.Parse($"""
            <gml:Point srsName="EPSG:3857" srsDimension="{srsDimension}" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>{posText}</gml:pos>
            </gml:Point>
            """), 3857);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [InlineData("10 20 30 40")]
    [InlineData("10")]
    public void ParseTransactionGeometry_PosWithoutSrsDimensionAndInvalidCount_IsRejected(string posText)
    {
        var act = () => Wfs20Handler.ParseTransactionGeometry(XElement.Parse($"""
            <gml:Point srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:pos>{posText}</gml:pos>
            </gml:Point>
            """), 3857);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void ParseTransactionGeometry_CircularArcAtEpsg3857Coordinates_DensifiesCurve()
    {
        const double centerX = -13_627_000d;
        const double centerY = 4_545_000d;
        const double radius = 400d;
        var midOffset = radius * Math.Sqrt(0.5d);

        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <gml:Curve srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:segments>
                <gml:Arc>
                  <gml:posList>{centerX + radius:R} {centerY:R} {centerX + midOffset:R} {centerY + midOffset:R} {centerX:R} {centerY + radius:R}</gml:posList>
                </gml:Arc>
              </gml:segments>
            </gml:Curve>
            """)), 3857);

        geometry.Coordinates.Length.Should().BeGreaterThan(3);
        foreach (var coordinate in geometry.Coordinates)
        {
            double.Hypot(coordinate.X - centerX, coordinate.Y - centerY)
                .Should().BeApproximately(radius, 1e-3);
        }
    }

    [UnitTest]
    public void ParseTransactionGeometry_CircleAtEpsg3857Coordinates_DensifiesClosedRing()
    {
        const double centerX = -13_627_000d;
        const double centerY = 4_545_000d;
        const double radius = 100d;
        var x1 = centerX + radius;
        var y1 = centerY;
        var x2 = centerX + (radius * Math.Cos(2d * Math.PI / 3d));
        var y2 = centerY + (radius * Math.Sin(2d * Math.PI / 3d));
        var x3 = centerX + (radius * Math.Cos(4d * Math.PI / 3d));
        var y3 = centerY + (radius * Math.Sin(4d * Math.PI / 3d));

        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <gml:Curve srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:segments>
                <gml:Circle>
                  <gml:posList>{x1:R} {y1:R} {x2:R} {y2:R} {x3:R} {y3:R}</gml:posList>
                </gml:Circle>
              </gml:segments>
            </gml:Curve>
            """)), 3857);

        geometry.Coordinates.Length.Should().BeGreaterThan(4);
        geometry.Coordinates[0].Equals2D(geometry.Coordinates[^1]).Should().BeTrue();
        foreach (var coordinate in geometry.Coordinates)
        {
            double.Hypot(coordinate.X - centerX, coordinate.Y - centerY)
                .Should().BeApproximately(radius, 1e-3);
        }
    }

    [UnitTest]
    public void ParseTransactionGeometry_CircularArcAtUtmCoordinates_DensifiesCurve()
        => AssertQuarterArcDensifies("EPSG:32618", 32618, (500_000d, 4_649_000d, 100d, 1e-3));

    [UnitTest]
    public void ParseTransactionGeometry_CircularArcAtGeographicCoordinates_DensifiesCurve()
        => AssertQuarterArcDensifies("urn:ogc:def:crs:OGC:1.3:CRS84", 4326, (-122.4d, 37.8d, 0.002d, 1e-7));

    private static void AssertQuarterArcDensifies(
        string srsName,
        int srid,
        (double CenterX, double CenterY, double Radius, double Tolerance) arc)
    {
        var midOffset = arc.Radius * Math.Sqrt(0.5d);
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <gml:Curve srsName="{srsName}" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:segments>
                <gml:Arc>
                  <gml:posList>{arc.CenterX + arc.Radius:R} {arc.CenterY:R} {arc.CenterX + midOffset:R} {arc.CenterY + midOffset:R} {arc.CenterX:R} {arc.CenterY + arc.Radius:R}</gml:posList>
                </gml:Arc>
              </gml:segments>
            </gml:Curve>
            """)), srid);

        geometry.Coordinates.Length.Should().BeGreaterThan(3);
        foreach (var coordinate in geometry.Coordinates)
        {
            double.Hypot(coordinate.X - arc.CenterX, coordinate.Y - arc.CenterY)
                .Should().BeApproximately(arc.Radius, arc.Tolerance);
        }
    }

    [UnitTest]
    public void ParseTransactionGeometry_CollinearArcAtProjectedCoordinates_KeepsControlPoints()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:Curve srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:segments>
                <gml:Arc>
                  <gml:posList>-13627000 4545000 -13626900 4545100 -13626800 4545200</gml:posList>
                </gml:Arc>
              </gml:segments>
            </gml:Curve>
            """), 3857);

        geometry.Coordinates.Should().Equal(
            new Coordinate(-13627000d, 4545000d),
            new Coordinate(-13626900d, 4545100d),
            new Coordinate(-13626800d, 4545200d));
    }

    [UnitTest]
    public void ParseTransactionGeometry_CollinearDecimalArcAtProjectedCoordinates_PreservesExactControlPoints()
    {
        var geometry = Wfs20Handler.ParseTransactionGeometry(XElement.Parse("""
            <gml:Curve srsName="EPSG:3857" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:segments>
                <gml:Arc>
                  <gml:posList>-13626107.74 4545174.92 -13626541.53 4545587.17 -13626975.32 4545999.42</gml:posList>
                </gml:Arc>
              </gml:segments>
            </gml:Curve>
            """), 3857);

        geometry.Coordinates.Should().Equal(
            new Coordinate(-13626107.74d, 4545174.92d),
            new Coordinate(-13626541.53d, 4545587.17d),
            new Coordinate(-13626975.32d, 4545999.42d));
    }
}
