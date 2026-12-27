// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Infrastructure.Services;

public sealed class GeometryOutputProcessorTests
{
    private static readonly GeometryLimits _simplifyLimits = new()
    {
        MaxVerticesPerGeometry = 0,
        MaxCoordinatePrecision = -1,
        SimplifyTolerance = 10d
    };

    private static readonly GeometryLimits _roundingLimits = new()
    {
        MaxVerticesPerGeometry = 0,
        MaxCoordinatePrecision = 2,
        SimplifyTolerance = null
    };

    [UnitTest]
    public void ApplyLimits_WithWgs84Geometry_ConvertsMetersToDegreesBeforeSimplifying()
    {
        var geometry = new GeometryFactory(new PrecisionModel(), 4326).CreateLineString(
        [
            new Coordinate(0d, 0d),
            new Coordinate(0.1d, 0.0005d),
            new Coordinate(0.2d, 0d)
        ]);

        var result = GeometryOutputProcessor.ApplyLimits(geometry, _simplifyLimits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(3);
    }

    [UnitTest]
    public void ApplyLimits_WithHighLatitudeWgs84Geometry_ScalesToleranceWithCosineLatitude()
    {
        var limits = new GeometryLimits
        {
            MaxVerticesPerGeometry = 0,
            MaxCoordinatePrecision = -1,
            SimplifyTolerance = 100d
        };

        // At equator (lat=0), 100m is ~0.000898 deg (< 0.0012 deg offset), so all 3 vertices are kept.
        var equatorLine = new GeometryFactory(new PrecisionModel(), 4326).CreateLineString(
        [
            new Coordinate(0d, 0d),
            new Coordinate(0.1d, 0.0012d),
            new Coordinate(0.2d, 0d)
        ]);
        // At lat=75 deg, cos(75 deg) ~ 0.2588, so geometric-mean meters/deg is ~56,593 m/deg and
        // 100m is ~0.001767 deg (> 0.0012 deg offset), simplifying the middle vertex.
        var highLatLine = new GeometryFactory(new PrecisionModel(), 4326).CreateLineString(
        [
            new Coordinate(0d, 75d),
            new Coordinate(0.1d, 75.0012d),
            new Coordinate(0.2d, 75d)
        ]);

        var equatorResult = GeometryOutputProcessor.ApplyLimits(equatorLine, limits);
        var highLatResult = GeometryOutputProcessor.ApplyLimits(highLatLine, limits);

        equatorResult!.NumPoints.Should().Be(3);
        highLatResult!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public void ApplyLimits_WithUnsupportedProjectedGeometry_SkipsSimplification()
    {
        var geometry = new GeometryFactory(new PrecisionModel(), 2230).CreateLineString(
        [
            new Coordinate(0d, 0d),
            new Coordinate(10d, 5d),
            new Coordinate(20d, 0d)
        ]);

        var result = GeometryOutputProcessor.ApplyLimits(geometry, _simplifyLimits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(3);
    }

    [UnitTest]
    public void ApplyLimits_WithWebMercatorGeometry_UsesMeterTolerance()
    {
        var geometry = new GeometryFactory(new PrecisionModel(), 3857).CreateLineString(
        [
            new Coordinate(0d, 0d),
            new Coordinate(10d, 5d),
            new Coordinate(20d, 0d)
        ]);

        var result = GeometryOutputProcessor.ApplyLimits(geometry, _simplifyLimits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public void ApplyLimits_WithSridlessGeometryAndRequestSrid_SimplifiesInThatSrid()
    {
        var limits = GeometryOutputProcessor.ForGeometrySrid(GeometryOutputProcessor.CreateEffectiveLimits(
            _simplifyLimits, precisionOverride: null, simplifyToleranceOverride: 100d, forceSimplify: true), 4326);

        var result = GeometryOutputProcessor.ApplyLimits(WiggleWithoutSrid(), limits);

        result!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public void ApplyLimits_WithSridlessGeometryAndNoRequestSrid_SkipsSimplification()
    {
        var limits = GeometryOutputProcessor.CreateEffectiveLimits(
            _simplifyLimits, precisionOverride: null, simplifyToleranceOverride: 100d, forceSimplify: true);

        var result = GeometryOutputProcessor.ApplyLimits(WiggleWithoutSrid(), limits);

        result!.NumPoints.Should().Be(20);
    }

    [UnitTest]
    public void ApplyLimits_WithExplicitGeometrySrid_UsesGeometrySridOverRequestSrid()
    {
        // A 20-vertex line in EPSG:3857 (metres) whose 10 m wiggle simplifies under 100 m in 3857,
        // whereas interpreting those metre coordinates as 4326 degrees would not simplify at 100 m.
        var line = new GeometryFactory(new PrecisionModel(), 3857).CreateLineString(
            Enumerable.Range(0, 20).Select(static i => new Coordinate(i * 100d, (i % 2) * 10d)).ToArray());
        var limits = GeometryOutputProcessor.ForGeometrySrid(GeometryOutputProcessor.CreateEffectiveLimits(
            _simplifyLimits, precisionOverride: null, simplifyToleranceOverride: 100d, forceSimplify: true), 4326);

        var result = GeometryOutputProcessor.ApplyLimits(line, limits);

        result!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public void ApplyLimits_WithSharedGeometry_RoundsACopy()
    {
        var shared = CreatePrecisePointZ();

        var result = (Point)GeometryOutputProcessor.ApplyLimits(shared, _roundingLimits)!;

        result.Should().NotBeSameAs(shared);
        result.X.Should().Be(1.12);
        shared.X.Should().Be(1.123456);
    }

    [UnitTest]
    public void ApplyLimitsInPlace_WithOwnedGeometry_RoundsInPlace()
    {
        var owned = CreatePrecisePointZ();

        var result = GeometryOutputProcessor.ApplyLimitsInPlace(owned, _roundingLimits);

        result.Should().BeSameAs(owned);
        owned.X.Should().Be(1.12);
        owned.Y.Should().Be(2.99);
    }

    [UnitTest]
    public void ApplyLimitsInPlace_RepeatedPrecision_OnlyAllocatesForBoundsInvalidation()
    {
        const int Iterations = 512;
        var line = WiggleWithoutSrid();
        GeometryOutputProcessor.ApplyLimitsInPlace(line, _roundingLimits);

        var baseline = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
        {
            line.GeometryChanged();
        }

        var invalidation = GC.GetAllocatedBytesForCurrentThread() - baseline;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
        {
            GeometryOutputProcessor.ApplyLimitsInPlace(line, _roundingLimits);
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(invalidation + 1024);
    }

    [UnitTest]
    public void ApplyLimitsInPlace_RoundedPolygon_RefreshesAllCachedEnvelopes()
    {
        var shell = new LinearRing([new(0, 0), new(5.125, 0), new(0, 5.125), new(0, 0)]);
        var hole = new LinearRing([new(1, 1), new(1, 2.125), new(2.125, 1), new(1, 1)]);
        var polygon = new Polygon(shell, [hole]);
        var owned = new MultiPolygon([polygon]);
        owned.EnvelopeInternal.MaxX.Should().Be(5.125);
        hole.EnvelopeInternal.MaxY.Should().Be(2.125);

        GeometryOutputProcessor.ApplyLimitsInPlace(owned, _roundingLimits);

        owned.EnvelopeInternal.MaxX.Should().Be(5.13);
        polygon.EnvelopeInternal.MaxY.Should().Be(5.13);
        shell.EnvelopeInternal.MaxX.Should().Be(5.13);
        hole.EnvelopeInternal.MaxY.Should().Be(2.13);
    }

    [UnitTest]
    public void ApplyGeoServicesLimitsInPlace_MeasuredPoint_RoundsOnlyXAndYAwayFromZero()
    {
        var owned = new Point(new CoordinateZM(-1.125, 1.125, -2.125, 2.125));

        GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(owned, _roundingLimits);

        owned.X.Should().Be(-1.13);
        owned.Y.Should().Be(1.13);
        owned.Z.Should().Be(-2.125);
        owned.M.Should().Be(2.125);
    }

    [UnitTest]
    public void ApplyGeoServicesLimitsInPlace_MeasuredLine_RoundsOnlyXAndYOfEveryVertex()
    {
        var owned = new LineString(
            [new CoordinateZM(-1.125, 1.125, -2.125, 2.125), new CoordinateZM(3.375, -3.375, 4.625, -4.625)]);

        GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(owned, _roundingLimits);

        var vertices = owned.Coordinates.Select(static vertex => (vertex.X, vertex.Y, vertex.Z, vertex.M));
        vertices.Should().Equal((-1.13, 1.13, -2.125, 2.125), (3.38, -3.38, 4.625, -4.625));
    }

    [UnitTest]
    public void ApplyDimensionFilter_WithSharedGeometry_DropsZOnACopy()
    {
        var shared = CreatePrecisePointZ();

        var copied = GeometryOutputProcessor.ApplyDimensionFilter(shared, includeZ: false, includeM: false);

        copied.Should().NotBeSameAs(shared);
        double.IsNaN(copied.Coordinate.Z).Should().BeTrue();
        shared.Z.Should().Be(7.5);
    }

    [UnitTest]
    public void ApplyDimensionFilterInPlace_WithOwnedGeometry_DropsZInPlace()
    {
        var owned = CreatePrecisePointZ();

        var filtered = GeometryOutputProcessor.ApplyDimensionFilterInPlace(owned, includeZ: false, includeM: false);

        filtered.Should().BeSameAs(owned);
        double.IsNaN(owned.Coordinate.Z).Should().BeTrue();
    }

    [UnitTest]
    public void GeoParquetFeatureWriter_ProcessGeometry_With3DPoint_EmitsStrictIsoSqlMmWkb()
    {
        var point3D = CreatePrecisePointZ();
        point3D.SRID = 4326;
        var inputEwkb = new NetTopologySuite.IO.WKBWriter(
            NetTopologySuite.IO.ByteOrder.LittleEndian,
            handleSRID: true,
            emitZ: true,
            emitM: false)
        { Strict = false }.Write(point3D);

        var outputWkb = GeoParquetFeatureWriter.ProcessGeometry(
            inputEwkb,
            outputSrid: 4326,
            geometryLimits: new GeometryLimits(),
            returnZ: true,
            returnM: false);

        outputWkb.Should().NotBeNull();
        // ISO SQL/MM Point Z type code is 1001 (not PostGIS EWKB 0x80000001).
        var typeCode = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(outputWkb.AsSpan(1, 4));
        typeCode.Should().Be(1001u);
    }

    [UnitTest]
    public void ApplyLimits_LongZigzagLine_DoesNotOverflowStackAndReturnsBoundedResult()
    {
        var line = CreateZigzagLine(110_000, srid: 3857);

        var result = GeometryOutputProcessor.ApplyLimits(line, _simplifyLimits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(110_000);
    }

    [UnitTest]
    public void ApplyLimits_ZigzagLineOnSmallStack_DoesNotRecursePerVertex()
    {
        var line = CreateZigzagLine(10_000, srid: 3857);

        var result = SmallStackThread.Run(() => GeometryOutputProcessor.ApplyLimits(line, _simplifyLimits));

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(10_000);
    }

    [UnitTest]
    public void ApplyLimits_LongSmoothLine_StillSimplifiesIteratively()
    {
        var coordinates = Enumerable.Range(0, 5_000)
            .Select(static i => new Coordinate(i * 10d, 0d))
            .ToArray();
        var line = new GeometryFactory(new PrecisionModel(), 3857).CreateLineString(coordinates);

        var result = GeometryOutputProcessor.ApplyLimits(line, _simplifyLimits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public void ApplyLimits_LongPolygonRing_SkipsTopologySimplifyAndStillRoundsCoordinates()
    {
        var ringCoordinates = Enumerable.Range(0, 4_000)
            .Select(static i =>
            {
                var angle = 2 * Math.PI * i / 4_000;
                return new Coordinate(100.1234 + (50 * Math.Cos(angle)), 100.5678 + (50 * Math.Sin(angle)));
            })
            .ToList();
        ringCoordinates.Add(ringCoordinates[0].Copy());
        var polygon = new GeometryFactory(new PrecisionModel(), 3857).CreatePolygon([.. ringCoordinates]);
        var limits = new GeometryLimits
        {
            MaxVerticesPerGeometry = 0,
            MaxCoordinatePrecision = 2,
            SimplifyTolerance = 1d,
        };

        var result = GeometryOutputProcessor.ApplyLimits(polygon, limits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(ringCoordinates.Count);
        result.Coordinate.X.Should().Be(Math.Round(ringCoordinates[0].X, 2, MidpointRounding.AwayFromZero));
    }

    private static LineString CreateZigzagLine(int vertexCount, int srid)
        => new GeometryFactory(new PrecisionModel(), srid).CreateLineString(
            Enumerable.Range(0, vertexCount)
                .Select(static i => new Coordinate(i * 10d, (i % 2) * 100d))
                .ToArray());

    private static Point CreatePrecisePointZ()
        => new GeometryFactory().CreatePoint(new CoordinateZ(1.123456, 2.987654, 7.5));

    // Decoded OGC WKB carries no SRID; a 20-vertex line that wiggles by about 10 m.
    private static LineString WiggleWithoutSrid() => new GeometryFactory().CreateLineString(
        Enumerable.Range(0, 20).Select(static i => new Coordinate(i * 0.001d, (i % 2) * 0.0001d)).ToArray());
}
