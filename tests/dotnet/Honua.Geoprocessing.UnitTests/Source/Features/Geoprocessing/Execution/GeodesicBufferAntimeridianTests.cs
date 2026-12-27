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

    [UnitTest]
    public void BufferGeodesic_LineCrossingTheAntimeridian_StaysLocalAndSplitsAcross180()
    {
        var line = Wgs84.CreateLineString([new Coordinate(179.9, 0.0), new Coordinate(-179.9, 0.0)]);

        var buffered = GeodesicGeometryOperations.BufferGeodesic(line, BufferMeters, CancellationToken.None);

        buffered.Should().BeOfType<MultiPolygon>();
        buffered.SRID.Should().Be(4326);
        buffered.NumGeometries.Should().Be(2);
        for (var index = 0; index < buffered.NumGeometries; index++)
        {
            var part = buffered.GetGeometryN(index).EnvelopeInternal;
            part.Width.Should().BeLessThan(1.0, "a line across 180 degrees must not span the globe");
            part.MinX.Should().BeGreaterThanOrEqualTo(-180.0);
            part.MaxX.Should().BeLessThanOrEqualTo(180.0);
        }

        var lineLength = GeodesicGeometryOperations.ComputeEllipsoidalDistanceMeters(0.0, 179.9, 0.0, -179.9);
        var expectedArea = 2.0 * BufferMeters * lineLength + Math.PI * BufferMeters * BufferMeters;
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(buffered)
            .Should().BeApproximately(expectedArea, expectedArea * 0.03);
    }

    [UnitTest]
    public async Task SplitAtAntimeridian_HugeFiniteEnvelope_RejectsUnsupportedWrapRange()
    {
        var huge = Wgs84.ToGeometry(new Envelope(-1e12, 1e12, -10.0, 10.0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var act = async () => await Task.Run(() => GeodesicGeometryOperations.SplitAtAntimeridian(huge, cts.Token))
            .WaitAsync(TimeSpan.FromSeconds(2));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public async Task SplitAtAntimeridian_NonFiniteEnvelope_RejectsUnsupportedWrapRange()
    {
        var coords = new[]
        {
            new Coordinate(double.NegativeInfinity, 0.0),
            new Coordinate(0.0, 10.0),
            new Coordinate(double.PositiveInfinity, 0.0),
            new Coordinate(double.NegativeInfinity, 0.0)
        };
        var nonFinite = Wgs84.CreatePolygon(coords);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var act = async () => await Task.Run(() => GeodesicGeometryOperations.SplitAtAntimeridian(nonFinite, cts.Token))
            .WaitAsync(TimeSpan.FromSeconds(2));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public void BufferGeodesic_PolarPointWithMaxDistance_RejectsOversizedWrapRange()
    {
        var polar = Wgs84.CreatePoint(new Coordinate(0.0, 89.9));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var act = () => GeodesicGeometryOperations.BufferGeodesic(
            polar, GeodesicGeometryOperations.MaxGeodesicBufferMeters, cts.Token);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public void BufferGeodesic_PolarPointWithSupportedDistance_ReturnsNormalizedLongitudeBounds()
    {
        var polar = Wgs84.CreatePoint(new Coordinate(179.5, 89.8));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var buffered = GeodesicGeometryOperations.BufferGeodesic(polar, 15_000.0, cts.Token);

        buffered.IsEmpty.Should().BeFalse();
        buffered.EnvelopeInternal.MinX.Should().BeGreaterThanOrEqualTo(-180.0);
        buffered.EnvelopeInternal.MaxX.Should().BeLessThanOrEqualTo(180.0);
    }

    [UnitTest]
    public void BufferGeodesic_NearPolarPointWith600KmDistance_ReturnsPolarCapInsteadOfThrowing()
    {
        var nearPolar = Wgs84.CreatePoint(new Coordinate(0.0, 89.9));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var buffered = GeodesicGeometryOperations.BufferGeodesic(nearPolar, 600_000.0, cts.Token);

        buffered.IsEmpty.Should().BeFalse();
        buffered.SRID.Should().Be(4326);
        buffered.EnvelopeInternal.MinX.Should().BeApproximately(-180.0, 1e-9);
        buffered.EnvelopeInternal.MaxX.Should().BeApproximately(180.0, 1e-9);
        buffered.EnvelopeInternal.MaxY.Should().BeApproximately(90.0, 1e-9);
        buffered.EnvelopeInternal.MinY.Should().BeLessThan(89.9);
    }

    // 0..10N all the way around WGS 84 is ~4.409e13 m^2, a cap beyond 80 degrees ~3.91e12 m^2.
    [UnitTheory]
    [InlineData("POLYGON((-180 0, 180 0, 180 10, -180 10, -180 0))", 4.4089e13)]
    [InlineData("POLYGON((-180 0, 0 0, 180 0, 180 10, -180 10, -180 0))", 4.4089e13)]
    [InlineData("POLYGON((-180 0, 180 0, 180 10, -180 10, -170 5, -180 0))", 4.3477e13)]
    [InlineData("POLYGON((-179.99999999 0, 179.99999999 0, 179.99999999 10, -179.99999999 10, -179.99999999 0))", 4.4089e13)]
    [InlineData("POLYGON((-179 0, 0 0, 179 0, 179 10, 0 10, -179 10, -179 0))", 4.3844e13)]
    [InlineData("POLYGON((0 80, 120 80, -120 80, 0 80))", 3.91e12)]
    [InlineData("POLYGON((0 80, -120 80, 120 80, 0 80))", 3.91e12)]
    [InlineData("POLYGON((0 80, 120 80, 180 80, -180 80, -120 80, 0 80))", 3.91e12)]
    [InlineData("POLYGON((-180 80, -60 80, 60 80, 180 80, -180 80))", 3.91e12)]
    [InlineData("POLYGON((0 -80, -120 -80, 120 -80, 0 -80))", 3.91e12)]
    [InlineData("POLYGON((-180 -90, 180 -90, 180 -80, 60 -80, -60 -80, -180 -80, -180 -90))", 3.91e12)]
    public void ComputeGeodesicAreaSquareMeters_WorldWideAndPolarRings_ReturnPhysicalAreas(string wkt, double expected)
        => AreaOf(wkt).Should().BeApproximately(expected, expected * 0.01);

    [UnitTheory]
    [InlineData("POLYGON((170 0, -170 0, -170 10, 170 10, 170 0))")]
    [InlineData("POLYGON((170 0, 170 10, -170 10, -170 0, 170 0))")]
    [InlineData("POLYGON((170 0, 180 0, -180 0, -170 0, -170 10, -180 10, 180 10, 170 10, 170 0))")]
    [InlineData("POLYGON((170 0, 180 0, 180 5, -180 5, -180 0, -170 0, -170 10, -180 10, 180 10, 170 10, 170 0))")]
    public void ComputeGeodesicAreaSquareMeters_RingCrossingTheAntimeridian_MatchesTheSameRingElsewhere(string wkt)
    {
        var elsewhere = AreaOf("POLYGON((0 0, 20 0, 20 10, 0 10, 0 0))");

        AreaOf(wkt).Should().BeApproximately(elsewhere, elsewhere * 1e-9);
    }

    [UnitTest]
    public void ComputeGeodesicAreaSquareMeters_RingFollowingTheAntimeridianBeforeCrossingIt_MatchesTheSameRingElsewhere()
    {
        var elsewhere = AreaOf("POLYGON((10 10, 10 20, 20 25, 0 25, 10 10))");

        AreaOf("POLYGON((180 10, -180 10, -180 20, -170 25, 170 25, 180 10))")
            .Should().BeApproximately(elsewhere, elsewhere * 1e-9);
    }

    [UnitTest]
    public void ComputeGeodesicAreaSquareMeters_RingWoundTwiceAroundThePole_IsRejected()
    {
        var measure = () => AreaOf("POLYGON((0 80, 120 80, -120 80, 0 80, 120 80, -120 80, 0 80))");

        measure.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public void ComputeGeodesicAreaSquareMeters_WorldBandWithHole_SubtractsTheHole()
    {
        const string shell = "(-180 0, 180 0, 180 10, -180 10, -180 0)";
        const string hole = "(0 2, 0 8, 10 8, 10 2, 0 2)";
        var expected = AreaOf($"POLYGON({shell})") - AreaOf($"POLYGON({hole})");

        AreaOf($"POLYGON({shell}, {hole})").Should().BeApproximately(expected, expected * 1e-9);
    }

    private static double AreaOf(string wkt)
        => GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(new NetTopologySuite.IO.WKTReader().Read(wkt));
}
