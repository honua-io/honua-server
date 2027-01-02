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

        if (queryParams.Distance is < 0)
        {
            throw new ArgumentException("Distance must be non-negative.");
        }

        var relationPattern = ResolveRelationPattern(relationship, queryParams.RelationParam);
        if (queryParams.Distance is > 0)
        {
            return BuildBufferedSpatialFilter(
                new BufferedSpatialFilterInput
                {
                    WkbBytes = wkbBytes,
                    Relationship = relationship,
                    RelationPattern = relationPattern,
                    InputSrid = inputSrid,
                    LinearMetersPerUnit = linearMetersPerUnit
                },
                queryParams);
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
            RelationPattern = relationPattern,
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

    private readonly record struct BufferedSpatialFilterInput
    {
        public required byte[] WkbBytes { get; init; }
        public required SpatialRelationship Relationship { get; init; }
        public string? RelationPattern { get; init; }
        public int? InputSrid { get; init; }
        public double? LinearMetersPerUnit { get; init; }
    }

    private static string? ResolveRelationPattern(SpatialRelationship relationship, string? rawRelationParam)
    {
        if (relationship == SpatialRelationship.Relation)
        {
            return ParseRelationPattern(rawRelationParam);
        }

        if (!string.IsNullOrWhiteSpace(rawRelationParam))
        {
            _ = ParseRelationPattern(rawRelationParam);
        }

        return null;
    }

    private static SpatialFilter BuildBufferedSpatialFilter(
        BufferedSpatialFilterInput input,
        QueryParameters queryParams)
    {
        var (distance, unit) = NormalizeDistance(queryParams.Distance!.Value, queryParams.Units, input.LinearMetersPerUnit);
        if (input.Relationship == SpatialRelationship.Intersects)
        {
            return SpatialFilter.CreateDistanceFilter(
                input.WkbBytes,
                distance,
                unit,
                withinDistance: true,
                input.InputSrid) with
            {
                ReturnDistance = queryParams.ReturnDistance
            };
        }

        return new SpatialFilter
        {
            Geometry = input.WkbBytes,
            SpatialRelationship = input.Relationship,
            RelationPattern = input.RelationPattern,
            Srid = input.InputSrid,
            Distance = distance,
            DistanceUnit = unit,
            ReturnDistance = queryParams.ReturnDistance,
            IsSimpleEnvelope = false,
            AllowEnvelopeOnly = false,
            AntimeridianSplit = false
        };
    }

    private static SpatialRelationship ParseSpatialRelationship(string? spatialRel)
    {
        if (string.Equals(spatialRel, "esriSpatialRelRelation", StringComparison.OrdinalIgnoreCase))
        {
            return SpatialRelationship.Relation;
        }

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

    internal static string ParseRelationPattern(string? relationParam)
    {
        if (string.IsNullOrWhiteSpace(relationParam))
        {
            throw new ArgumentException("relationParam is required when spatialRel is esriSpatialRelRelation.");
        }

        var normalized = relationParam.Trim().ToUpperInvariant();
        if (normalized.Length != 9 || !normalized.All(static ch => ch is '0' or '1' or '2' or 'T' or 'F' or '*'))
        {
            throw new ArgumentException(
                "relationParam must be a 9-character DE-9IM pattern containing only 0, 1, 2, T, F, or *.");
        }

        return normalized;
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
        RequireFiniteMeters(normalized.Distance);
        RequireFiniteMeters(DistanceConversions.ToMeters(normalized.Distance, normalized.Unit));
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
