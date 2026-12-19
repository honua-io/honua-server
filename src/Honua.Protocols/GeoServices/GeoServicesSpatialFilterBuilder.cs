// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesSpatialFilterBuilder
{
    internal const string InvalidSpatialRelMessagePrefix = "Invalid spatialRel value:";

    public static SpatialFilter BuildSpatialFilter(
        QueryParameters queryParams,
        GeoServicesGeometry geometry,
        int? inputSrid,
        int? maxCurveVertices = null,
        double? linearMetersPerUnit = null)
    {
        var wkbBytes = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(
            geometry,
            inputSrid,
            maxCurveVertices);

        if (queryParams.NearestCount.HasValue && queryParams.NearestCount.Value > 0)
        {
            return SpatialFilter.CreateKnnFilter(
                wkbBytes,
                queryParams.NearestCount.Value,
                queryParams.ReturnDistance,
                inputSrid);
        }

        var relationship = ParseSpatialRelationship(queryParams.SpatialRel);
        if (relationship is SpatialRelationship.WithinDistance or SpatialRelationship.BeyondDistance)
        {
            if (!queryParams.Distance.HasValue || queryParams.Distance.Value <= 0)
            {
                throw new ArgumentException("Distance parameter is required for distance-based spatial queries");
            }

            var (distance, unit) = NormalizeDistance(queryParams.Distance.Value, queryParams.Units, linearMetersPerUnit);
            return SpatialFilter.CreateDistanceFilter(
                wkbBytes,
                distance,
                unit,
                relationship == SpatialRelationship.WithinDistance,
                inputSrid) with
            {
                // `returnDistance` is spec-compliant for the general /query operation: the
                // store computes the geodesic distance from the query geometry for each
                // matched feature when this flag is set, not only for KNN queries.
                ReturnDistance = queryParams.ReturnDistance
            };
        }

        if (queryParams.Distance.HasValue && !double.IsFinite(queryParams.Distance.Value))
        {
            throw new ArgumentException("Distance must be a finite number.");
        }

        // GSR semantics: a `distance` (+ optional `units`) supplied alongside the default
        // intersects relationship buffers the input geometry by that distance before the
        // spatial test, matching every feature within the buffer. Without this, the distance
        // was silently ignored and an exact intersects against a point returned nothing.
        // A buffer is applied only for intersects; another relationship with a distance would
        // silently run its exact predicate, so it is refused.
        if (queryParams.Distance is > 0 && relationship != SpatialRelationship.Intersects)
        {
            throw new ArgumentException(
                $"distance is supported with esriSpatialRelIntersects only, not {queryParams.SpatialRel}.");
        }

        if (queryParams.Distance is > 0)
        {
            var (distance, unit) = NormalizeDistance(queryParams.Distance.Value, queryParams.Units, linearMetersPerUnit);
            return SpatialFilter.CreateDistanceFilter(
                wkbBytes,
                distance,
                unit,
                withinDistance: true,
                inputSrid) with
            {
                ReturnDistance = queryParams.ReturnDistance
            };
        }

        var isSimpleEnvelope = geometry is
        {
            Xmin: double xmin,
            Ymin: not null,
            Xmax: double xmax,
            Ymax: not null
        } && xmin <= xmax;
        var envelopeMinX = geometry.Xmin;
        var envelopeMinY = geometry.Ymin;
        var envelopeMaxX = geometry.Xmax;
        var envelopeMaxY = geometry.Ymax;
        var crossesAntimeridian = false;
        if (inputSrid is int geographicSrid
            && SpatialReference.Create(geographicSrid).IsGeographic
            && envelopeMinX.HasValue
            && envelopeMinY.HasValue
            && envelopeMaxX.HasValue
            && envelopeMaxY.HasValue
            && GeographicEnvelope.TryNormalize(
                envelopeMinX.Value,
                envelopeMinY.Value,
                envelopeMaxX.Value,
                envelopeMaxY.Value,
                out var normalized,
                out _))
        {
            crossesAntimeridian = normalized.CrossesAntimeridian;
            isSimpleEnvelope = !crossesAntimeridian;
            // The SQL envelope fast path must use the same bounds as the normalized WKB.
            envelopeMinX = normalized.West;
            envelopeMinY = normalized.South;
            envelopeMaxX = normalized.East;
            envelopeMaxY = normalized.North;
        }

        return new SpatialFilter
        {
            Geometry = wkbBytes,
            SpatialRelationship = relationship,
            Srid = inputSrid,
            ReturnDistance = queryParams.ReturnDistance,
            IsSimpleEnvelope = isSimpleEnvelope,
            AllowEnvelopeOnly = relationship == SpatialRelationship.EnvelopeIntersects && isSimpleEnvelope,
            EnvelopeMinX = isSimpleEnvelope ? envelopeMinX : null,
            EnvelopeMinY = isSimpleEnvelope ? envelopeMinY : null,
            EnvelopeMaxX = isSimpleEnvelope ? envelopeMaxX : null,
            EnvelopeMaxY = isSimpleEnvelope ? envelopeMaxY : null,
            AntimeridianSplit = crossesAntimeridian
        };
    }

    private static SpatialRelationship ParseSpatialRelationship(string? spatialRel)
    {
        return spatialRel?.ToLowerInvariant() switch
        {
            "esrispatialrelintersects" or null => SpatialRelationship.Intersects,
            "esrispatialrelindexintersects" => SpatialRelationship.EnvelopeIntersects,
            "esrispatialrelcontains" => SpatialRelationship.Contains,
            "esrispatialrelwithin" => SpatialRelationship.Within,
            "esrispatialrelenvelopeintersects" => SpatialRelationship.EnvelopeIntersects,
            "esrispatialrelcrosses" => SpatialRelationship.Crosses,
            "esrispatialreltouches" => SpatialRelationship.Touches,
            "esrispatialreloverlaps" => SpatialRelationship.Overlaps,
            "esrispatialreldisjoint" => SpatialRelationship.Disjoint,
            "esrispatialrelequals" => SpatialRelationship.Equals,
            "withindistance" => SpatialRelationship.WithinDistance,
            "beyonddistance" => SpatialRelationship.BeyondDistance,
            _ => throw new ArgumentException($"{InvalidSpatialRelMessagePrefix} {spatialRel}")
        };
    }

    private const double MetersPerNauticalMile = 1852.0;

    private const double MetersPerUsNauticalMile = 1853.248;

    private static (double Distance, DistanceUnit Unit) NormalizeDistance(
        double distance,
        string? units,
        double? linearMetersPerUnit)
    {
        if (!double.IsFinite(distance))
        {
            throw new ArgumentException("Distance must be a finite number.");
        }

        if (string.IsNullOrWhiteSpace(units))
        {
            return linearMetersPerUnit is double factor && factor > 0 && double.IsFinite(factor)
                ? (RequireFiniteMeters(distance * factor), DistanceUnit.Meters)
                : (distance, DistanceUnit.Meters);
        }

        var normalized = MapDistanceUnit(distance, units);
        var factorToMeters = normalized.Unit switch
        {
            DistanceUnit.Meters => 1.0,
            DistanceUnit.Feet => 0.3048,
            DistanceUnit.Kilometers => 1000.0,
            DistanceUnit.Miles => 1609.344,
            _ => 1.0
        };
        RequireFiniteMeters(normalized.Distance);
        RequireFiniteMeters(normalized.Distance * factorToMeters);
        return normalized;
    }

    private static (double Distance, DistanceUnit Unit) MapDistanceUnit(double distance, string units)
        => units.ToLowerInvariant() switch
        {
            "esrisrunit_meter" => (distance, DistanceUnit.Meters),
            "esrisrunit_foot" => (distance, DistanceUnit.Feet),
            "esrisrunit_surveyfoot" => (distance * (1200.0 / 3937.0), DistanceUnit.Meters),
            "esrisrunit_kilometer" => (distance, DistanceUnit.Kilometers),
            "esrisrunit_statutemile" => (distance, DistanceUnit.Miles),
            "esrisrunit_nauticalmile" => (distance * MetersPerNauticalMile, DistanceUnit.Meters),
            "esrisrunit_usnauticalmile" => (distance * MetersPerUsNauticalMile, DistanceUnit.Meters),
            "meters" or "m" => (distance, DistanceUnit.Meters),
            "feet" or "ft" => (distance, DistanceUnit.Feet),
            "kilometers" or "km" => (distance, DistanceUnit.Kilometers),
            "miles" or "mi" => (distance, DistanceUnit.Miles),
            "nauticalmiles" or "nm" => (distance * MetersPerNauticalMile, DistanceUnit.Meters),
            _ => throw new ArgumentException($"Unsupported distance units: {units}")
        };

    private static double RequireFiniteMeters(double meters)
        => double.IsFinite(meters)
            ? meters
            : throw new ArgumentException("Distance overflows after unit conversion.");
}
