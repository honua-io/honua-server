// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GeodesicBufferTallGeometryTests
{
    private const double BufferMeters = 10_000;
    private const double WestEdge = -100.0;
    private static readonly GeometryFactory Wgs84 = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);

    public static TheoryData<Geometry> TallGeometries => new()
    {
        Wgs84.CreateLineString([new Coordinate(WestEdge, 24), new Coordinate(WestEdge, 50)]),
        Wgs84.ToGeometry(new Envelope(WestEdge, WestEdge + 5, 24, 50)),
        Wgs84.CreateMultiPointFromCoords([new Coordinate(WestEdge, 25), new Coordinate(WestEdge, 37), new Coordinate(WestEdge, 49)]),
        Wgs84.CreateGeometryCollection(
        [
            Wgs84.CreatePoint(new Coordinate(WestEdge, 25)),
            Wgs84.CreateLineString([new Coordinate(WestEdge, 36), new Coordinate(WestEdge, 50)]),
        ]),
    };

    [Theory]
    [MemberData(nameof(TallGeometries))]
    [Trait("Tier", "Fast")]
    public void BufferGeodesic_TallGeometry_HasTheRequestedWidthAtBothLatitudeExtremes(Geometry tall)
    {
        var buffered = GeodesicGeometryOperations.BufferGeodesic(tall, BufferMeters, CancellationToken.None);

        buffered.IsValid.Should().BeTrue();
        buffered.SRID.Should().Be(4326);
        foreach (var latitude in new[] { 25.0, 49.0 })
        {
            WestwardReachMeters(buffered, latitude).Should().BeApproximately(BufferMeters, BufferMeters * 0.015);
        }
    }

    [UnitTest]
    public void BufferGeodesic_TallLineCrossingTheAntimeridian_HasTheRequestedWidthOnBothSides()
    {
        var line = Wgs84.CreateLineString([new Coordinate(180, 10), new Coordinate(180, 60)]);

        var buffered = GeodesicGeometryOperations.BufferGeodesic(line, BufferMeters, CancellationToken.None);

        buffered.Should().BeOfType<MultiPolygon>().Which.NumGeometries.Should().Be(2);
        var length = GeodesicGeometryOperations.ComputeEllipsoidalDistanceMeters(10, 180, 60, 180);
        var expectedArea = 2 * BufferMeters * length + Math.PI * BufferMeters * BufferMeters;
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(buffered)
            .Should().BeApproximately(expectedArea, expectedArea * 0.01);
    }

    [UnitTest]
    public void BufferGeodesic_SelfIntersectingTallPolygon_StillBuffers()
    {
        var bowtie = Wgs84.CreatePolygon(
        [
            new Coordinate(0, 10), new Coordinate(10, 50), new Coordinate(0, 50), new Coordinate(10, 10), new Coordinate(0, 10),
        ]);

        var buffered = GeodesicGeometryOperations.BufferGeodesic(bowtie, BufferMeters, CancellationToken.None);

        buffered.IsEmpty.Should().BeFalse();
        buffered.EnvelopeInternal.MaxY.Should().BeGreaterThan(50);
        buffered.EnvelopeInternal.MinY.Should().BeLessThan(10);
    }

    private static double WestwardReachMeters(Geometry buffered, double latitude)
    {
        var parallel = Wgs84.CreateLineString([new Coordinate(WestEdge - 5, latitude), new Coordinate(WestEdge, latitude)]);
        var west = buffered.Intersection(parallel).EnvelopeInternal.MinX;
        return GeodesicGeometryOperations.ComputeEllipsoidalDistanceMeters(latitude, west, latitude, WestEdge);
    }
}
