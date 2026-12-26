// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Geometries;
using Honua.Infrastructure.Filtering;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.Stac.Services;

internal static class StacFilterHelpers
{
    private static readonly GeometryFactory Wgs84Factory = new(new PrecisionModel(), 4326);

    [ThreadStatic]
    private static GeometryWkbWriter? _wkbWriter;

    private static GeometryWkbWriter GetWkbWriter() => _wkbWriter ??= new GeometryWkbWriter();

    public static SpatialFilter? ParseBbox(string bbox)
    {
        var parsed = BoundingBoxOrdinates.Parse(bbox);
        if (!parsed.Succeeded)
        {
            return null;
        }

        if (!TryExtractBbox2D(parsed.Ordinates, out var west, out var south, out var east, out var north, out _))
        {
            return null;
        }

        return CreateBboxSpatialFilter(west, south, east, north);
    }

    internal static bool TryValidateBboxCoordinates(
        double west,
        double south,
        double east,
        double north,
        out string? error)
    {
        if (!double.IsFinite(west) || !double.IsFinite(south) || !double.IsFinite(east) || !double.IsFinite(north))
        {
            error = "bbox contains a non-finite numeric value.";
            return false;
        }

        if (south > north)
        {
            error = "bbox latitude values are out of range.";
            return false;
        }

        if (south < -90.0 || south > 90.0 || north < -90.0 || north > 90.0)
        {
            error = "bbox latitude values are out of range.";
            return false;
        }

        if (west < -180.0 || west > 180.0 || east < -180.0 || east > 180.0)
        {
            error = "bbox longitude values are out of range.";
            return false;
        }

        error = null;
        return true;
    }

    internal static bool TryExtractBbox2D(
        IReadOnlyList<double> values,
        out double west,
        out double south,
        out double east,
        out double north,
        out string? error)
    {
        west = south = east = north = 0;

        if (values.Count is not 4 and not 6)
        {
            error = "bbox must contain four or six numeric values.";
            return false;
        }

        (west, south, east, north) = BoundingBoxOrdinates.Horizontal(values);

        if (!TryValidateBboxCoordinates(west, south, east, north, out error))
        {
            return false;
        }

        if (values.Count == 6)
        {
            var minZ = values[2];
            var maxZ = values[5];
            if (!double.IsFinite(minZ) || !double.IsFinite(maxZ))
            {
                error = "bbox contains a non-finite numeric value.";
                return false;
            }

            if (minZ > maxZ)
            {
                error = "bbox elevation values are out of range.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static SpatialFilter CreateBboxSpatialFilter(double west, double south, double east, double north)
    {
        Geometry geometry;
        if (west > east)
        {
            var eastHemisphere = CreateBboxPolygon(west, south, 180.0, north);
            var westHemisphere = CreateBboxPolygon(-180.0, south, east, north);
            geometry = Wgs84Factory.CreateMultiPolygon([eastHemisphere, westHemisphere]);
        }
        else
        {
            geometry = Wgs84Factory.ToGeometry(new Envelope(west, east, south, north));
        }

        var wkb = GetWkbWriter().Write(geometry);
        var isSimpleEnvelope = west <= east;

        return new SpatialFilter
        {
            Geometry = wkb,
            SpatialRelationship = SpatialRelationship.Intersects,
            Srid = 4326,
            IsSimpleEnvelope = isSimpleEnvelope,
            AllowEnvelopeOnly = isSimpleEnvelope,
            EnvelopeMinX = isSimpleEnvelope ? west : null,
            EnvelopeMinY = isSimpleEnvelope ? south : null,
            EnvelopeMaxX = isSimpleEnvelope ? east : null,
            EnvelopeMaxY = isSimpleEnvelope ? north : null,
            AntimeridianSplit = !isSimpleEnvelope
        };
    }

    private static Polygon CreateBboxPolygon(double minX, double minY, double maxX, double maxY)
        => Wgs84Factory.CreatePolygon(
            [
                new Coordinate(minX, minY),
                new Coordinate(maxX, minY),
                new Coordinate(maxX, maxY),
                new Coordinate(minX, maxY),
                new Coordinate(minX, minY)
            ]);

    public static bool TryCreateIntersectsSpatialFilter(
        string? intersectsGeoJson,
        IGeometryService geometryService,
        out SpatialFilter? spatialFilter,
        out string? error)
    {
        spatialFilter = null;
        error = null;

        if (string.IsNullOrWhiteSpace(intersectsGeoJson))
        {
            return true;
        }

        try
        {
            var wkb = geometryService.ConvertGeoJsonToWkb(intersectsGeoJson, srid: 4326);
            if (wkb is null)
            {
                error = "Invalid intersects geometry.";
                return false;
            }

            spatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Intersects, srid: 4326);
            return true;
        }
        catch (ArgumentException)
        {
            error = "Invalid intersects geometry.";
            return false;
        }
    }

    public static bool IsValidDatetimeSyntax(string datetime)
        => ParseDatetimeWithField(datetime, "_syntax_check_") is not null;

    public static TemporalFilter? ParseDatetime(string datetime, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var timeField = ResolveTemporalField(resource, out var endTimeField);
        if (string.IsNullOrWhiteSpace(timeField))
        {
            // No acquisition time is available to intersect the requested interval.
            return null;
        }

        var holdsWholeDays = resource.SchemaFields.Any(field =>
            field.Type == MetadataV2FieldType.Date && string.Equals(field.Name, timeField, StringComparison.OrdinalIgnoreCase));
        return ParseDatetimeWithField(datetime, timeField, endTimeField) is { } filter
            ? filter with { PropertyType = holdsWholeDays ? TemporalPropertyType.Date : TemporalPropertyType.DateTime }
            : null;
    }

    internal static string? ResolveTemporalField(MetadataV2Object resource, out string? endTimeField)
    {
        endTimeField = null;

        var temporal = resource.ReadTemporalFields();
        var configured = temporal.StartTimeField;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (resource.IsHiddenSchemaField(configured))
            {
                return null;
            }

            // Propagate a distinct configured end field so the shared filter pipeline applies
            // interval-intersection semantics ([start, COALESCE(end, start)]). Ignore an end
            // field that matches the start field to preserve instant semantics.
            var configuredEnd = temporal.EndTimeField;
            if (!string.IsNullOrWhiteSpace(configuredEnd) &&
                !string.Equals(configuredEnd, configured, StringComparison.OrdinalIgnoreCase) &&
                !resource.IsHiddenSchemaField(configuredEnd))
            {
                endTimeField = configuredEnd;
            }

            return configured;
        }

        ReadOnlySpan<string> fallbackCandidates = TemporalFieldDefaults.TemporalFallbackFieldNames;
        var visibleFields = resource.VisibleSchemaFields().ToArray();

        foreach (var candidate in fallbackCandidates)
        {
            var temporalField = visibleFields.FirstOrDefault(field =>
                string.Equals(field.Name, candidate, StringComparison.OrdinalIgnoreCase)
                && field.Type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time
                    or MetadataV2FieldType.TimestampOffset);

            if (temporalField is not null)
            {
                if (string.Equals(temporalField.Name, "start_datetime", StringComparison.OrdinalIgnoreCase))
                {
                    endTimeField = visibleFields.FirstOrDefault(field =>
                        string.Equals(field.Name, "end_datetime", StringComparison.OrdinalIgnoreCase) &&
                        field.Type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time
                            or MetadataV2FieldType.TimestampOffset)?.Name;
                }
                return temporalField.Name;
            }
        }
        return null;
    }

    private static TemporalFilter? ParseDatetimeWithField(string datetime, string timeField, string? endTimeField = null)
    {
        var parts = datetime.Split('/');
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;

        if (parts.Length == 1)
        {
            if (TryParseRfc3339DateTime(parts[0], out var instant))
            {
                start = instant;
                end = instant;
            }
            else
            {
                return null;
            }
        }
        else if (parts.Length == 2)
        {
            if (!IsOpenIntervalBound(parts[0]))
            {
                if (!TryParseRfc3339DateTime(parts[0], out var s))
                {
                    return null;
                }
                start = s;
            }
            if (!IsOpenIntervalBound(parts[1]))
            {
                if (!TryParseRfc3339DateTime(parts[1], out var e))
                {
                    return null;
                }
                end = e;
            }
        }
        else
        {
            return null;
        }

        if (start is null && end is null)
        {
            // A doubly-open / empty interval (datetime=../.., /, /.., ../) is not a valid
            // OGC API-Features / STAC datetime value: an interval must have at least one
            // bounded (closed) end. The STAC API conformance validator requires these to be
            // rejected with 400, so return null here to fail the caller's syntax guard.
            return null;
        }
        if (start > end)
        {
            return null;
        }

        return new TemporalFilter
        {
            PropertyName = timeField,
            PropertyType = TemporalPropertyType.DateTime,
            EndPropertyName = endTimeField,
            Start = start,
            End = end,
        };
    }

    private static bool IsOpenIntervalBound(string value)
        => value.Length == 0 || string.Equals(value, "..", StringComparison.Ordinal);

    private static bool TryParseRfc3339DateTime(string value, out DateTimeOffset timestamp)
    {
        var normalized = value.Trim();
        if (normalized.Length == 0)
        {
            timestamp = default;
            return false;
        }

        if (normalized.Contains(',', StringComparison.Ordinal))
        {
            timestamp = default;
            return false;
        }

        if (normalized.Length > 10 && normalized[10] == 't')
        {
            normalized = normalized[..10] + "T" + normalized[11..];
        }

        if (normalized.EndsWith('z'))
        {
            normalized = normalized[..^1] + "Z";
        }

        var fractionalSeparator = normalized.IndexOf('.', StringComparison.Ordinal);
        if (fractionalSeparator >= 0)
        {
            var offsetStart = normalized.IndexOfAny(['Z', '+', '-'], fractionalSeparator + 1);
            if (offsetStart > fractionalSeparator)
            {
                var fractionalLength = offsetStart - fractionalSeparator - 1;
                if (fractionalLength == 0 ||
                    normalized.AsSpan(fractionalSeparator + 1, fractionalLength).IndexOfAnyExceptInRange('0', '9') >= 0)
                {
                    timestamp = default;
                    return false;
                }

                if (fractionalLength > 7)
                {
                    normalized = normalized[..(fractionalSeparator + 8)] + normalized[offsetStart..];
                }
            }
        }

        if (!HasExplicitRfc3339TimeZone(normalized))
        {
            timestamp = default;
            return false;
        }

        return DateTimeOffset.TryParse(
            normalized,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out timestamp);
    }

    private static bool HasExplicitRfc3339TimeZone(string value)
    {
        if (value.Length < 20 || value[10] != 'T' ||
            value[13] != ':' || value[16] != ':' ||
            !char.IsAsciiDigit(value[17]) || !char.IsAsciiDigit(value[18]))
        {
            return false;
        }

        if (value.EndsWith('Z'))
        {
            return true;
        }

        var plusOffset = value.LastIndexOf('+');
        var minusOffset = value.LastIndexOf('-');
        var offsetStart = Math.Max(plusOffset, minusOffset);
        return offsetStart > 10 &&
               value.Length - offsetStart == 6 &&
               value[offsetStart + 3] == ':';
    }
}
