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
    public void ComputeGeodesicAreaSquareMeters_GlobalWideAndPolarBands_ReturnPhysicalAreas()
    {
        // 0..10N full 360-degree band on WGS84 is ~4.409e13 m^2.
        var fullBand = Wgs84.CreatePolygon(
        [
            new Coordinate(-180, 0), new Coordinate(180, 0), new Coordinate(180, 10),
            new Coordinate(-180, 10), new Coordinate(-180, 0)
        ]);
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(fullBand)
            .Should().BeApproximately(4.4089e13, 4.4089e13 * 0.01);

        // 0..10N 358-degree band (-179..179) is ~4.384e13 m^2, not the 2-degree complement strip.
        var wideBand = Wgs84.CreatePolygon(
        [
            new Coordinate(-179, 0), new Coordinate(179, 0), new Coordinate(179, 10),
            new Coordinate(-179, 10), new Coordinate(-179, 0)
        ]);
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(wideBand)
            .Should().BeApproximately(4.3844e13, 4.3844e13 * 0.01);

        // Polar cap north of 80N is ~3.91e12 m^2, not equator-referenced (~2.51e14 m^2).
        var northCap = Wgs84.CreatePolygon(
        [
            new Coordinate(0, 80), new Coordinate(120, 80), new Coordinate(-120, 80), new Coordinate(0, 80)
        ]);
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(northCap)
            .Should().BeApproximately(3.91e12, 3.91e12 * 0.02);

        // Opposite-winding south polar cap south of 80S is also ~3.91e12 m^2.
        var southCap = Wgs84.CreatePolygon(
        [
            new Coordinate(0, -80), new Coordinate(-120, -80), new Coordinate(120, -80), new Coordinate(0, -80)
        ]);
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(southCap)
            .Should().BeApproximately(3.91e12, 3.91e12 * 0.02);

        // Multiple polar windings are rejected rather than folded into a single hemisphere offset.
        var doubleWoundNorthCap = Wgs84.CreatePolygon(
        [
            new Coordinate(0, 80), new Coordinate(120, 80), new Coordinate(-120, 80),
            new Coordinate(0, 80), new Coordinate(120, 80), new Coordinate(-120, 80),
            new Coordinate(0, 80)
        ]);
        var act = () => GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(doubleWoundNorthCap);
        act.Should().Throw<ArgumentOutOfRangeException>();

        // Subtracting an interior hole preserves the outer band area minus the hole area.
        var hole = Wgs84.CreateLinearRing(
        [
            new Coordinate(0, 2), new Coordinate(0, 8), new Coordinate(10, 8),
            new Coordinate(10, 2), new Coordinate(0, 2)
        ]);
        var fullBandWithHole = Wgs84.CreatePolygon(fullBand.Shell, [hole]);
        var holeArea = GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(Wgs84.CreatePolygon(hole));
        GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters(fullBandWithHole)
            .Should().BeApproximately(4.4089e13 - holeArea, 4.4089e13 * 0.01);
    }
}
