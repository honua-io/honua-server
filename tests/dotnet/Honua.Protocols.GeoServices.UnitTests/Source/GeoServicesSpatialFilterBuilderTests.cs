// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

public sealed class GeoServicesSpatialFilterBuilderTests
{
    [UnitTheory]
    [InlineData(4326, 190d, 200d, -170d, -160d)]
    [InlineData(4326, -200d, -190d, 160d, 170d)]
    [InlineData(4326, 0d, 360d, -180d, 180d)]
    [InlineData(4326, -10d, 10d, -10d, 10d)]
    [InlineData(3857, 190d, 200d, 190d, 200d)]
    public void BuildSpatialFilter_SimpleEnvelope_FastBoundsMatchGeometry(
        int srid, double west, double east, double expectedWest, double expectedEast)
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelEnvelopeIntersects" },
            new GeoServicesGeometry { Xmin = west, Ymin = -10d, Xmax = east, Ymax = 10d },
            srid);

        filter.IsSimpleEnvelope.Should().BeTrue();
        filter.AllowEnvelopeOnly.Should().BeTrue();
        filter.AntimeridianSplit.Should().BeFalse();
        filter.EnvelopeMinX.Should().Be(expectedWest);
        filter.EnvelopeMaxX.Should().Be(expectedEast);

        var bounds = new WKBReader().Read(filter.Geometry).EnvelopeInternal;
        filter.EnvelopeMinX.Should().Be(bounds.MinX);
        filter.EnvelopeMinY.Should().Be(bounds.MinY);
        filter.EnvelopeMaxX.Should().Be(bounds.MaxX);
        filter.EnvelopeMaxY.Should().Be(bounds.MaxY);
    }

    [UnitTest]
    public void BuildSpatialFilter_OmittedUnits_UsesLinearUnitOfQuerySpatialReference()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters
            {
                SpatialRel = "esriSpatialRelIntersects",
                Distance = 500
            },
            new GeoServicesGeometry { X = 0, Y = 0 },
            2263,
            linearMetersPerUnit: CrsLinearUnitFactor.UsSurveyFootMeters);

        filter.Distance.Should().BeApproximately(500d * CrsLinearUnitFactor.UsSurveyFootMeters, 1e-9);
        filter.DistanceUnit.Should().Be(DistanceUnit.Meters);
    }

    [UnitTest]
    public void BuildSpatialFilter_ExplicitMeters_IgnoresLinearUnitFactor()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters
            {
                SpatialRel = "esriSpatialRelIntersects",
                Distance = 500,
                Units = "esriSRUnit_Meter"
            },
            new GeoServicesGeometry { X = 0, Y = 0 },
            2263,
            linearMetersPerUnit: CrsLinearUnitFactor.UsSurveyFootMeters);

        filter.Distance.Should().Be(500);
        filter.DistanceUnit.Should().Be(DistanceUnit.Meters);
    }

    [UnitTest]
    public void BuildSpatialFilter_OmittedUnitsWithoutLinearFactor_StaysInMetres()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters
            {
                SpatialRel = "esriSpatialRelIntersects",
                Distance = 500
            },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);

        filter.Distance.Should().Be(500);
        filter.DistanceUnit.Should().Be(DistanceUnit.Meters);
    }

    [UnitTest]
    public void BuildSpatialFilter_WithDatelineCrossingEnvelope_ReturnsMultiPolygon()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters(),
            new GeoServicesGeometry
            {
                Xmin = 170,
                Ymin = -10,
                Xmax = -170,
                Ymax = 10,
                SpatialReference = new GeoServicesSpatialReference { Wkid = 4326 }
            },
            4326);

        filter.Srid.Should().Be(4326);
        filter.AntimeridianSplit.Should().BeTrue();
        filter.IsSimpleEnvelope.Should().BeFalse();

        var geometry = new WKBReader().Read(filter.Geometry);
        geometry.Should().BeOfType<MultiPolygon>();

        var multiPolygon = (MultiPolygon)geometry;
        multiPolygon.NumGeometries.Should().Be(2);
    }

    [UnitTest]
    public void BuildSpatialFilter_WithUnwrappedPacificEnvelope_FoldsAcrossTheAntimeridian()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters(),
            new GeoServicesGeometry
            {
                Xmin = 170,
                Ymin = -10,
                Xmax = 190,
                Ymax = 10
            },
            4326);

        filter.AntimeridianSplit.Should().BeTrue();

        var multiPolygon = new WKBReader().Read(filter.Geometry).Should().BeOfType<MultiPolygon>().Subject;
        multiPolygon.NumGeometries.Should().Be(2);
        multiPolygon.Coordinates.Should().OnlyContain(coordinate => coordinate.X >= -180d && coordinate.X <= 180d);
    }

    [UnitTest]
    public void BuildSpatialFilter_IndexIntersects_MapsToEnvelopeIntersects()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelIndexIntersects" },
            new GeoServicesGeometry { Xmin = -10d, Ymin = -10d, Xmax = 10d, Ymax = 10d },
            4326);

        filter.SpatialRelationship.Should().Be(SpatialRelationship.EnvelopeIntersects);
        filter.AllowEnvelopeOnly.Should().BeTrue();
    }

    [UnitTest]
    public void BuildSpatialFilter_ExplicitUsSurveyFootUnits_ScalesToMeters()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters
            {
                SpatialRel = "esriSpatialRelIntersects",
                Distance = 3937d,
                Units = "esriSRUnit_SurveyFoot"
            },
            new GeoServicesGeometry { X = 0, Y = 0 },
            2263);

        filter.Distance.Should().BeApproximately(1200d, 1e-9);
        filter.DistanceUnit.Should().Be(DistanceUnit.Meters);
    }

    [UnitTheory]
    [InlineData("esriSpatialRelContains", SpatialRelationship.Contains)]
    [InlineData("esriSpatialRelWithin", SpatialRelationship.Within)]
    [InlineData("esriSpatialRelTouches", SpatialRelationship.Touches)]
    [InlineData("esriSpatialRelEnvelopeIntersects", SpatialRelationship.EnvelopeIntersects)]
    [InlineData("esriSpatialRelCrosses", SpatialRelationship.Crosses)]
    [InlineData("esriSpatialRelOverlaps", SpatialRelationship.Overlaps)]
    public void BuildSpatialFilter_DistanceWithNonIntersectsRelationship_PreservesRelationshipAndDistance(
        string spatialRel,
        SpatialRelationship expectedRelationship)
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = spatialRel, Distance = 500, Units = "esriSRUnit_Foot" },
            new GeoServicesGeometry { X = 0, Y = 0 },
            2229);

        filter.SpatialRelationship.Should().Be(expectedRelationship);
        filter.Distance.Should().Be(500);
        filter.DistanceUnit.Should().Be(DistanceUnit.Feet);
        filter.IsSimpleEnvelope.Should().BeFalse();
        filter.AllowEnvelopeOnly.Should().BeFalse();
    }

    [UnitTest]
    public void BuildSpatialFilter_ZeroDistanceWithContains_KeepsTheExactPredicate()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelContains", Distance = 0 },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);

        filter.SpatialRelationship.Should().Be(SpatialRelationship.Contains);
    }

    [UnitTest]
    public void BuildSpatialFilter_NegativeDistanceWithIntersects_ThrowsArgumentException()
    {
        var act = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelIntersects", Distance = -100 },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);

        act.Should().Throw<ArgumentException>()
            .WithMessage("Distance must be non-negative.");
    }

    [UnitTest]
    public void BuildSpatialFilter_NegativeDistanceWithNearestCount_ThrowsArgumentException()
    {
        var act = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { NearestCount = 5, Distance = -100 },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);

        act.Should().Throw<ArgumentException>()
            .WithMessage("Distance must be non-negative.");
    }
}
