// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.Query)]
public sealed class GrpcSpatialFilterContractTests
{
    [Theory]
    [InlineData(Proto.DistanceUnit.Unspecified, 10, DistanceUnit.Meters)]
    [InlineData(Proto.DistanceUnit.Meters, 10, DistanceUnit.Meters)]
    [InlineData(Proto.DistanceUnit.Feet, 10, DistanceUnit.Feet)]
    [InlineData(Proto.DistanceUnit.Kilometers, 10, DistanceUnit.Kilometers)]
    [InlineData(Proto.DistanceUnit.Miles, 10, DistanceUnit.Miles)]
    [InlineData(Proto.DistanceUnit.SurveyFeet, 3.048006096012192, DistanceUnit.Meters)]
    [InlineData(Proto.DistanceUnit.NauticalMiles, 18520, DistanceUnit.Meters)]
    public void ToFeatureQuery_SupportedDistanceUnit_PreservesPhysicalDistance(
        Proto.DistanceUnit unit, double expectedDistance, DistanceUnit expectedUnit)
    {
        var filter = PointFilter();
        filter.SpatialRelationship = Proto.SpatialRelationship.WithinDistance;
        filter.Distance = 10;
        filter.DistanceUnit = unit;

        var query = GrpcConversionHelpers.ToFeatureQuery(new Proto.QueryFeaturesRequest { SpatialFilter = filter });

        query.SpatialFilter!.Value.Distance!.Value.Should().BeApproximately(expectedDistance, 0.000000001);
        query.SpatialFilter.Value.DistanceUnit.Should().Be(expectedUnit);
    }

    [Theory]
    [InlineData(Proto.SpatialRelationship.Unspecified, SpatialRelationship.Intersects)]
    [InlineData(Proto.SpatialRelationship.Intersects, SpatialRelationship.Intersects)]
    [InlineData(Proto.SpatialRelationship.Within, SpatialRelationship.Within)]
    [InlineData(Proto.SpatialRelationship.Contains, SpatialRelationship.Contains)]
    [InlineData(Proto.SpatialRelationship.EnvelopeIntersects, SpatialRelationship.EnvelopeIntersects)]
    [InlineData(Proto.SpatialRelationship.Crosses, SpatialRelationship.Crosses)]
    [InlineData(Proto.SpatialRelationship.Touches, SpatialRelationship.Touches)]
    [InlineData(Proto.SpatialRelationship.Overlaps, SpatialRelationship.Overlaps)]
    [InlineData(Proto.SpatialRelationship.Disjoint, SpatialRelationship.Disjoint)]
    [InlineData(Proto.SpatialRelationship.Equals, SpatialRelationship.Equals)]
    [InlineData(Proto.SpatialRelationship.WithinDistance, SpatialRelationship.WithinDistance)]
    [InlineData(Proto.SpatialRelationship.BeyondDistance, SpatialRelationship.BeyondDistance)]
    [InlineData(Proto.SpatialRelationship.NearestNeighbor, SpatialRelationship.NearestNeighbor)]
    public void ToFeatureQuery_SupportedRelationship_PreservesRequestedRelationship(
        Proto.SpatialRelationship relationship, SpatialRelationship expected)
    {
        var filter = PointFilter();
        filter.SpatialRelationship = relationship;
        filter.Distance = 5;
        filter.NearestCount = 3;
        filter.ReturnDistance = true;

        var query = GrpcConversionHelpers.ToFeatureQuery(new Proto.QueryFeaturesRequest { SpatialFilter = filter });

        query.SpatialFilter!.Value.SpatialRelationship.Should().Be(expected);
        query.SpatialFilter.Value.NearestCount.Should().Be(3);
        query.SpatialFilter.Value.ReturnDistance.Should().BeTrue();
    }

    [UnitTest]
    public void ToFeatureQuery_NoSpatialFilter_RemainsUnfiltered()
    {
        var query = GrpcConversionHelpers.ToFeatureQuery(new Proto.QueryFeaturesRequest());

        query.SpatialFilter.Should().BeNull();
    }

    private static Proto.SpatialFilter PointFilter() => new()
    {
        Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = 10, Y = 20 } },
        SpatialReference = new Proto.SpatialReference { Wkid = 4326 }
    };
}
