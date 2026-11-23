// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Validation;

public sealed class AntimeridianCutTests
{
    private const string Crossing = "POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0))";
    private const string Touching = "POLYGON ((170 0, 180 0, 180 10, 170 10, 170 0))";
    private const string TouchingWest = "POLYGON ((-180 0, -170 0, -170 10, -180 10, -180 0))";
    private const string Inland = "POLYGON ((10 0, 20 0, 20 10, 10 10, 10 0))";

    [UnitTest]
    public void Cut_PolygonWithIsolatedSeamTouch_IgnoresPointFromClipping()
    {
        var geometry = Geographic("POLYGON ((180 0, -170 0, -170 20, 170 20, 170 10, -175 10, 180 0))");

        var cut = AntimeridianCutter.Cut(geometry);

        cut.Should().BeOfType<MultiPolygon>();
        cut.NumGeometries.Should().Be(2);
        cut.Area.Should().BeApproximately(275d, 1e-9);
        cut.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void Cut_LineCrossingGreenwichAndDateline_PreservesOrdinarySegmentsAndDirection()
    {
        var geometry = Geographic("LINESTRING (-10 0, 10 1, 170 2, -170 3)");
        var expected = Geographic("MULTILINESTRING ((-10 0, 10 1, 170 2, 180 2.5), (-180 2.5, -170 3))");

        var cut = AntimeridianCutter.Cut(geometry);
        var reversed = AntimeridianCutter.Cut(geometry.Reverse());

        cut.EqualsExact(expected).Should().BeTrue();
        reversed.EqualsExact(Geographic("MULTILINESTRING ((-170 3, -180 2.5), (180 2.5, 170 2, 10 1, -10 0))")).Should().BeTrue();
        cut.SRID.Should().Be(4326);
        AntimeridianCutter.Cut(cut).Should().BeSameAs(cut);
    }

    [UnitTest]
    public void Cut_LineTouchingSeamBeforeCrossing_PreservesBothSegments()
    {
        var geometry = Geographic("LINESTRING (180 0, -170 10, 170 20)");
        var expected = Geographic("MULTILINESTRING ((-180 0, -170 10, -180 15), (180 15, 170 20))");

        var cut = AntimeridianCutter.Cut(geometry);

        cut.EqualsExact(expected).Should().BeTrue();
        cut.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void Cut_LineEndingAtSeam_DoesNotCreateDegeneratePart()
    {
        var geometry = Geographic("LINESTRING (170 0, -180 10)");
        var expected = Geographic("LINESTRING (170 0, 180 10)");

        var cut = AntimeridianCutter.Cut(geometry);

        cut.EqualsExact(expected).Should().BeTrue();
        cut.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void Cut_LineAlongOppositeSeamRepresentations_PreservesLatitude()
    {
        var geometry = Geographic("LINESTRING (180 0, -180 10)");
        var expected = Geographic("LINESTRING (-180 0, -180 10)");

        var cut = AntimeridianCutter.Cut(geometry);

        cut.EqualsExact(expected).Should().BeTrue();
        cut.Length.Should().Be(10d);
    }

    [UnitTest]
    public void Cut_LineWithZAndM_InterpolatesBoundaryOrdinates()
    {
        var geometry = Geographic("LINESTRING ZM (170 0 10 100, -170 10 30 300)");

        var cut = AntimeridianCutter.Cut(geometry);

        cut.NumGeometries.Should().Be(2);
        var boundaries = cut.Coordinates.Where(coordinate => Math.Abs(Math.Abs(coordinate.X) - 180d) < 1e-9).ToArray();
        boundaries.Should().HaveCount(2);
        foreach (var boundary in boundaries)
        {
            boundary.Y.Should().Be(5d);
            boundary.Z.Should().Be(20d);
            boundary.M.Should().Be(200d);
        }
        cut.Coordinates.Should().OnlyContain(coordinate => !double.IsNaN(coordinate.Z) && !double.IsNaN(coordinate.M));
    }

    [UnitTest]
    public void Cut_CrossingRing_KeepsOnlyTheShortPacificSide()
    {
        var cut = AntimeridianCutter.Cut(Geographic(Crossing));

        cut.Should().BeOfType<MultiPolygon>();
        cut.Area.Should().BeApproximately(200d, 1d);
        MaxLongitudeSpan(cut).Should().BeLessThanOrEqualTo(20d);
    }

    [UnitTest]
    public void Cut_RingThatDoesNotCrossOrOnlyTouchesTheAntimeridian_IsUnchanged()
    {
        foreach (var wkt in new[] { Inland, Touching, TouchingWest })
        {
            var geometry = Geographic(wkt);
            AntimeridianCutter.Cut(geometry).Should().BeSameAs(geometry, wkt);
        }
    }

    [UnitTest]
    public void Cut_ProjectedRing_IsUnchanged()
    {
        var geometry = Geographic(Crossing);
        geometry.SRID = 3857;

        AntimeridianCutter.Cut(geometry).Should().BeSameAs(geometry);
    }

    [UnitTest]
    public void Cut_MixedCollection_KeepsPointsAndLines()
    {
        var polygon = Geographic(Crossing);
        var point = new Point(new Coordinate(10, 10)) { SRID = 4326 };
        var line = new LineString([new Coordinate(1, 1), new Coordinate(2, 2)]) { SRID = 4326 };
        var collection = new GeometryCollection([polygon, point, line]) { SRID = 4326 };

        var cut = AntimeridianCutter.Cut(collection);

        cut.Should().BeOfType<GeometryCollection>();
        cut.NumGeometries.Should().Be(3);
        cut.GetGeometryN(0).Should().BeOfType<MultiPolygon>();
        cut.GetGeometryN(0).Area.Should().BeApproximately(200d, 1d);
        cut.GetGeometryN(1).Should().BeOfType<Point>();
        cut.GetGeometryN(1).Coordinate.X.Should().Be(10d);
        cut.GetGeometryN(1).Coordinate.Y.Should().Be(10d);
        cut.GetGeometryN(2).Should().BeOfType<LineString>();
        cut.GetGeometryN(2).NumPoints.Should().Be(2);
        cut.SRID.Should().Be(4326);
    }

    [UnitTest]
    public void CutStoredGeometry_WebMercatorSource_CutsInTheGeographicTarget()
    {
        var mercator = WebMercator(Crossing);
        var inland = WebMercator(Inland);

        var cut = AntimeridianCutter.CutStoredGeometry(mercator, 4326);
        var unchanged = AntimeridianCutter.CutStoredGeometry(inland, 4326);

        cut.SRID.Should().Be(4326);
        cut.Should().BeOfType<MultiPolygon>();
        MaxLongitudeSpan(cut).Should().BeLessThanOrEqualTo(20d);
        cut.Area.Should().BeApproximately(200d, 1d);
        unchanged.Should().BeSameAs(inland);
        unchanged.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task ApplyEdits_InsertsTheSameCutImportWouldStore()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(Crossing));

        var edited = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);
        var imported = AntimeridianCutter.Cut(Geographic(Crossing));

        edited.IsValid.Should().BeTrue();
        var stored = new WKBReader().Read(edited.Geometry!);
        stored.Should().BeOfType<MultiPolygon>();
        MaxLongitudeSpan(stored).Should().BeLessThanOrEqualTo(20d);
        stored.Area.Should().BeApproximately(imported.Area, 1e-6);
    }

    [UnitTest]
    public async Task ApplyEdits_LeavesANonCrossingPolygonUnchanged()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(Touching));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Geometry.Should().BeSameAs(input);
    }

    [UnitTest]
    public async Task ApplyEdits_CutThatExceedsTheVertexLimit_IsRejected()
    {
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));
        geometryValidator.ValidateWkb(Arg.Any<byte[]?>())
            .Returns(GeometryValidationResult.Failure(
                ValidationErrorCode.TooManyVertices,
                "Geometry has too many vertices"));
        var validator = new FeatureMutationValidator(geometryValidator);
        var input = new WKBWriter().Write(new WKTReader().Read(Crossing));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("too many vertices");
        result.Geometry.Should().BeNull();
        geometryValidator.Received(1).ValidateWkb(Arg.Any<byte[]?>());
    }

    [UnitTest]
    public async Task ApplyEdits_ProjectedLayer_DoesNotCut()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(Crossing));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.WebMercator), input, CancellationToken.None);

        result.Geometry.Should().BeSameAs(input);
    }

    [UnitTheory]
    [InlineData("POLYGON ((999 0, 1000 0, 1000 1, 999 1, 999 0))", "Coordinate (999, 0)")]
    [InlineData("POLYGON ((0 95, 1 95, 1 96, 0 96, 0 95))", "Coordinate (0, 95)")]
    [InlineData("POLYGON ((-13600000 5700000, -13590000 5700000, -13590000 5710000, -13600000 5700000))", "Coordinate (-13600000, 5700000)")]
    public async Task ApplyEdits_GeographicLayer_RejectsCoordinateOutsideTheCrsRange(string wkt, string expectedCoordinate)
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(wkt));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(expectedCoordinate).And.Contain("EPSG:4326");
    }

    [UnitTheory]
    [InlineData(Touching)]
    [InlineData(TouchingWest)]
    [InlineData("POLYGON ((-10 -90, 10 -90, 10 90, -10 90, -10 -90))")]
    public async Task ApplyEdits_GeographicLayer_AcceptsCoordinatesOnTheCrsBounds(string wkt)
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(wkt));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public async Task ApplyEdits_ProjectedLayer_AcceptsCoordinatesBeyondGeographicRange()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var input = new WKBWriter().Write(new WKTReader().Read(
            "POLYGON ((-13600000 5700000, -13590000 5700000, -13590000 5710000, -13600000 5700000))"));

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.WebMercator), input, CancellationToken.None);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public void Cut_MultiPolygonWithCrossingAndGreenwichSibling_PreservesGreenwichPolygon()
    {
        var crossing = (Polygon)Geographic(Crossing);
        var greenwich = (Polygon)Geographic("POLYGON ((-5 51, 5 51, 5 52, -5 52, -5 51))");
        var multi = crossing.Factory.CreateMultiPolygon([crossing, greenwich]);
        multi.SRID = 4326;

        var cut = AntimeridianCutter.Cut(multi);

        cut.Should().BeOfType<MultiPolygon>();
        cut.NumGeometries.Should().Be(3, "crossing polygon splits into 2 parts while Greenwich polygon stays 1 intact part");
        cut.Area.Should().BeApproximately(210d, 1d);
        MaxLongitudeSpan(cut).Should().BeLessThanOrEqualTo(20d);
    }

    [UnitTest]
    public void Cut_MultiLineStringWithCrossingAndGreenwichSibling_PreservesGreenwichLine()
    {
        var crossingLine = (LineString)Geographic("LINESTRING (170 0, -170 10)");
        var greenwichLine = (LineString)Geographic("LINESTRING (-5 51, 5 52)");
        var multi = crossingLine.Factory.CreateMultiLineString([crossingLine, greenwichLine]);
        multi.SRID = 4326;

        var cut = AntimeridianCutter.Cut(multi);

        cut.Should().BeOfType<MultiLineString>();
        cut.NumGeometries.Should().Be(3);
        var preserved = (LineString)cut.GetGeometryN(2);
        preserved.GetCoordinateN(0).X.Should().Be(-5d);
        preserved.GetCoordinateN(1).X.Should().Be(5d);
    }

    [UnitTest]
    public async Task ApplyEdits_CrossingPolygonWithZAndM_PreservesDimensionsAndSrid()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var ring = factory.CreateLinearRing(
        [
            new CoordinateZM(170, 0, 15, 100),
            new CoordinateZM(-170, 0, 15, 200),
            new CoordinateZM(-170, 10, 25, 300),
            new CoordinateZM(170, 10, 25, 400),
            new CoordinateZM(170, 0, 15, 100)
        ]);
        var polygon = factory.CreatePolygon(ring);
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: true, emitM: true).Write(polygon);

        var edited = await validator.ValidateGeometryAsync(
            Resource(MetadataV2SpatialReference.Wgs84), input, CancellationToken.None);

        edited.IsValid.Should().BeTrue();
        var stored = new WKBReader().Read(edited.Geometry!);
        stored.Should().BeOfType<MultiPolygon>();
        stored.SRID.Should().Be(4326);
        stored.Coordinates.Should().OnlyContain(c => !double.IsNaN(c.Z) && !double.IsNaN(c.M));
    }

    private static Geometry Geographic(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        geometry.SRID = 4326;
        return geometry;
    }

    private static Geometry WebMercator(string wkt)
    {
        var geographic = Geographic(wkt);
        var copy = geographic.Copy();
        copy.Apply(new LonLatToWebMercatorFilter());
        copy.SRID = 3857;
        return copy;
    }

    private sealed class LonLatToWebMercatorFilter : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var (x, y) = WebMercatorMath.LonLatToWebMercator(seq.GetX(i), seq.GetY(i));
            seq.SetX(i, x);
            seq.SetY(i, y);
        }
    }

    private static double MaxLongitudeSpan(Geometry geometry)
    {
        var max = 0d;
        for (var i = 0; i < geometry.NumGeometries; i++)
        {
            if (geometry.GetGeometryN(i) is not Polygon polygon)
            {
                continue;
            }

            max = Math.Max(max, RingSpan(polygon.ExteriorRing));
        }

        return max;
    }

    private static double RingSpan(LineString ring)
    {
        var max = 0d;
        for (var i = 1; i < ring.NumPoints; i++)
        {
            max = Math.Max(max, Math.Abs(ring.GetCoordinateN(i).X - ring.GetCoordinateN(i - 1).X));
        }

        return max;
    }

    private static FeatureMutationValidator CreateValidator(GeometryValidationResult validationResult)
    {
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(validationResult));
        geometryValidator.ValidateWkb(Arg.Any<byte[]?>())
            .Returns(GeometryValidationResult.Success());
        return new FeatureMutationValidator(geometryValidator);
    }

    private static MetadataV2Object Resource(MetadataV2SpatialReference spatialReference) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = spatialReference,
            GeometryType = MetadataV2GeometryType.Polygon
        }
    };
}
