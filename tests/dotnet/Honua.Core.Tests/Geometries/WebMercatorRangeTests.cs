// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Geometries;

public sealed class WebMercatorRangeTests
{
    [UnitTest]
    public void Fit_LineCrossingTheAntimeridianAboveTheLatitudeLimit_StaysWithinOneDegreeOfTheSeam()
    {
        var fitted = WebMercatorRange.Fit(Read("LINESTRING (170 80, -170 90)"));

        fitted.IsEmpty.Should().BeFalse();
        fitted.Coordinates.Should().OnlyContain(coordinate => Math.Abs(coordinate.X) >= 170 && Math.Abs(coordinate.Y) <= WebMercatorRange.MaxLatitude);
    }

    [UnitTest]
    public void Fit_PointOnTheSeamBesideAPointBeyondIt_IsNotDuplicated()
    {
        var fitted = WebMercatorRange.Fit(Read("MULTIPOINT ((180 0), (190 1))"));

        fitted.NumGeometries.Should().Be(2);
        fitted.Coordinates.Should().ContainSingle(coordinate => coordinate.Y > 0).Which.X.Should().BeApproximately(-170, 1e-9);
    }

    [UnitTest]
    public void Fit_CollectionWithAMemberBeyondTheLatitudeLimit_KeepsTheMembersInRange()
    {
        var fitted = WebMercatorRange.Fit(Read("GEOMETRYCOLLECTION (POLYGON ((0 86, 10 86, 10 89, 0 89, 0 86)), POINT (10 20))"));

        fitted.IsEmpty.Should().BeFalse();
        fitted.Coordinates.Should().ContainSingle().Which.Should().Be(new Coordinate(10, 20));
    }

    [UnitTest]
    public void Fit_GeometryInRange_IsReturnedUnchanged()
    {
        var geometry = Read("POLYGON ((-158 21, -157 21, -157 22, -158 22, -158 21))");

        WebMercatorRange.Fit(geometry).Should().BeSameAs(geometry);
    }

    private static Geometry Read(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        geometry.SRID = 4326;
        return geometry;
    }
}
