// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DomainDistanceUnit = Honua.Core.Features.FeatureStore.Domain.DistanceUnit;
using DomainSpatialFilter = Honua.Core.Features.FeatureStore.Domain.SpatialFilter;
using DomainSpatialRelationship = Honua.Core.Features.FeatureStore.Domain.SpatialRelationship;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal static partial class GrpcConversionHelpers
{
    private static DomainSpatialFilter ToSpatialFilter(Proto.SpatialFilter filter)
    {
        if (filter.Geometry == null)
        {
            throw InvalidInputCoordinates("A spatial filter requires a geometry.");
        }
        if (!double.IsFinite(filter.Distance) || filter.Distance < 0 || filter.NearestCount < 0)
        {
            throw InvalidInputCoordinates("Distance must be finite and nonnegative, and nearest_count must be nonnegative.");
        }

        var geometryWkb = ProtoGeometryToWkb(filter.Geometry)
            ?? throw InvalidInputCoordinates("The spatial filter geometry must specify a supported shape.");
        var distance = NormalizeInputDistance(filter.Distance, filter.DistanceUnit);
        return new DomainSpatialFilter
        {
            Geometry = geometryWkb,
            Srid = ResolveSpatialFilterSrid(filter.SpatialReference),
            SpatialRelationship = ToDomainSpatialRelationship(filter.SpatialRelationship),
            Distance = distance.Value > 0 ? distance.Value : null,
            DistanceUnit = distance.Unit,
            NearestCount = filter.NearestCount > 0 ? filter.NearestCount : null,
            ReturnDistance = filter.ReturnDistance
        };
    }

    private static DomainSpatialRelationship ToDomainSpatialRelationship(Proto.SpatialRelationship relationship) =>
        relationship switch
        {
            Proto.SpatialRelationship.Unspecified or Proto.SpatialRelationship.Intersects => DomainSpatialRelationship.Intersects,
            Proto.SpatialRelationship.Within => DomainSpatialRelationship.Within,
            Proto.SpatialRelationship.Contains => DomainSpatialRelationship.Contains,
            Proto.SpatialRelationship.EnvelopeIntersects => DomainSpatialRelationship.EnvelopeIntersects,
            Proto.SpatialRelationship.Crosses => DomainSpatialRelationship.Crosses,
            Proto.SpatialRelationship.Touches => DomainSpatialRelationship.Touches,
            Proto.SpatialRelationship.Overlaps => DomainSpatialRelationship.Overlaps,
            Proto.SpatialRelationship.Disjoint => DomainSpatialRelationship.Disjoint,
            Proto.SpatialRelationship.Equals => DomainSpatialRelationship.Equals,
            Proto.SpatialRelationship.WithinDistance => DomainSpatialRelationship.WithinDistance,
            Proto.SpatialRelationship.BeyondDistance => DomainSpatialRelationship.BeyondDistance,
            Proto.SpatialRelationship.NearestNeighbor => DomainSpatialRelationship.NearestNeighbor,
            _ => throw InvalidInputCoordinates("The spatial relationship is not supported.")
        };

    private static (double Value, DomainDistanceUnit Unit) NormalizeInputDistance(double value, Proto.DistanceUnit unit)
    {
        var normalized = unit switch
        {
            Proto.DistanceUnit.Unspecified or Proto.DistanceUnit.Meters => (value, DomainDistanceUnit.Meters),
            Proto.DistanceUnit.Feet => (value, DomainDistanceUnit.Feet),
            Proto.DistanceUnit.Kilometers => (value, DomainDistanceUnit.Kilometers),
            Proto.DistanceUnit.Miles => (value, DomainDistanceUnit.Miles),
            Proto.DistanceUnit.SurveyFeet => (value * (1200.0 / 3937.0), DomainDistanceUnit.Meters),
            Proto.DistanceUnit.NauticalMiles => (value * 1852.0, DomainDistanceUnit.Meters),
            _ => throw InvalidInputCoordinates("The distance unit is not supported.")
        };
        if (!double.IsFinite(normalized.Item1))
        {
            throw InvalidInputCoordinates("The normalized distance must be finite.");
        }
        return normalized;
    }
}
