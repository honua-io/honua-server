// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.Tests.Source.FeatureServer;

[Protocol(ProtocolNames.FeatureServer)]
public sealed class GeoServicesGeometryConverterWave3Tests
{
    [UnitTheory]
    [Operation(Operations.Validation)]
    [InlineData(double.PositiveInfinity, 0.0, 3857)]
    [InlineData(double.NegativeInfinity, 0.0, 3857)]
    [InlineData(double.NaN, 0.0, 3857)]
    [InlineData(double.NaN, 0.0, 4326)]
    [InlineData(0.0, double.PositiveInfinity, 4326)]
    public void ConvertGeoServicesGeometryToNts_NonFinitePointCoordinates_ThrowsArgumentException(double x, double y, int srid)
    {
        var geometry = new GeoServicesGeometry
        {
            X = x,
            Y = y,
            SpatialReference = new GeoServicesSpatialReference { Wkid = srid }
        };

        Action act = () => GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(geometry);

        act.Should().Throw<ArgumentException>().WithMessage("*non-finite*");
    }

    [UnitTest]
    [Operation(Operations.Validation)]
    public void ConvertGeoServicesGeometryToNts_NonFiniteEnvelope_ThrowsArgumentException()
    {
        var geometry = new GeoServicesGeometry
        {
            Xmin = 0,
            Ymin = 0,
            Xmax = double.PositiveInfinity,
            Ymax = 10,
            SpatialReference = new GeoServicesSpatialReference { Wkid = 3857 }
        };

        Action act = () => GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(geometry);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [Operation(Operations.Validation)]
    [InlineData(double.PositiveInfinity, 0.0, 3857)]
    [InlineData(double.NaN, 0.0, 4326)]
    public void WriteWkb_NonFiniteNtsGeometry_ThrowsArgumentException(double x, double y, int srid)
    {
        var factory = new GeometryFactory(new PrecisionModel(), srid);
        var point = factory.CreatePoint(new Coordinate(x, y));

        Action act = () => GeoServicesGeometryConverter.WriteWkb(point);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [Operation(Operations.Validation)]
    [InlineData("""{"x":1e999,"y":0,"spatialReference":{"wkid":3857}}""")]
    [InlineData("""{"x":-1e999,"y":0,"spatialReference":{"wkid":4326}}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,"bad",10,0.5]}]],"spatialReference":{"wkid":3857}}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,0,1e-200,1e-200]}]],"spatialReference":{"wkid":3857}}""")]
    public void GeometryConverter_ConvertGeoServicesJsonToWkb_RejectsNonFiniteAndMalformedEllipticArc(string json)
    {
        var converter = new GeometryConverter();

        Action act = () => converter.ConvertGeoServicesJsonToWkb(json);

        act.Should().Throw<ArgumentException>();
    }
}
