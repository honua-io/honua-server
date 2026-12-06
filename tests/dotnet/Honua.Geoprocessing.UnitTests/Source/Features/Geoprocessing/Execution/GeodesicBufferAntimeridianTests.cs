// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GeodesicBufferAntimeridianTests
{
    private const double BufferMeters = 10_000;
    private static readonly GeometryFactory Wgs84 = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);

    [UnitTest]
    public void BufferGeodesic_CrossingTheAntimeridian_SplitsIntoPartsOnEachSide()
    {
        var buffered = GeodesicGeometryOperations.BufferGeodesic(
            Wgs84.CreatePoint(new Coordinate(179.95, -17)), BufferMeters, CancellationToken.None);

        buffered.Should().BeOfType<MultiPolygon>();
        buffered.SRID.Should().Be(4326);
        buffered.NumGeometries.Should().Be(2);
        for (var index = 0; index < buffered.NumGeometries; index++)
        {
            var part = buffered.GetGeometryN(index).EnvelopeInternal;
            part.Width.Should().BeLessThan(1.0, "each part stays on its own side of 180 degrees");
            part.MinX.Should().BeGreaterThanOrEqualTo(-180.0);
            part.MaxX.Should().BeLessThanOrEqualTo(180.0);
        }

        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(buffered)
            .Should().BeApproximately(Math.PI * BufferMeters * BufferMeters, Math.PI * BufferMeters * BufferMeters * 0.02);
    }

    [UnitTest]
    public void BufferGeodesic_AwayFromTheAntimeridian_StaysOnePolygon()
    {
        var buffered = GeodesicGeometryOperations.BufferGeodesic(
            Wgs84.CreatePoint(new Coordinate(-157.86, 21.3)), BufferMeters, CancellationToken.None);

        buffered.Should().BeOfType<Polygon>();
        buffered.EnvelopeInternal.Width.Should().BeLessThan(1.0);
    }
}
