// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Geometries;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Services;

// Keep the mutable reader local to one synchronous batch of geometries.
internal ref struct BoundedWkbReader
{
    private WKBReader? _reader;

    internal Geometry Read(byte[] wkb)
    {
        BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");
        return (_reader ??= new WKBReader()).Read(wkb);
    }
}

internal sealed class GeometryService : IGeometryService
{
    // WKBReader, WKTReader, GeoJsonReader, and GeoJsonWriter are NOT thread-safe —
    // their Read/Write methods mutate instance state (coordinate buffers, input-dimension
    // tracking). Because GeometryService is registered as a singleton, instances must not
    // be shared across concurrent requests. Constructing per call is cheap and AOT-safe.
    // See also: SpatialFilterHelpers uses [ThreadStatic] WKBWriter for the same reason.
    private static WKTReader NewWktReader() => new();
    private static GeoJsonReader NewGeoJsonReader() => GeoJsonReaders.Create();
    private static GeoJsonWriter NewGeoJsonWriter() => GeoJsonWriters.Create();

    private readonly GeometryLimits _geometryLimits;
    private readonly GeometryValidationOptions _validationOptions;

    public GeometryService(IOptions<LimitsOptions> limitsOptions)
    {
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
        _validationOptions = limitsOptions?.Value?.Validation ?? new GeometryValidationOptions();
    }

    public (bool HasZ, bool HasM) DetectZM(byte[]? wkb)
    {
        if (wkb == null || wkb.Length == 0)
        {
            return (false, false);
        }

        try
        {
            var geometry = new BoundedWkbReader().Read(wkb);
            return DetectZMFromGeometry(geometry);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Intentional: WKB from callers may be malformed/truncated in ways that surface as
            // varied exception types (parse, argument, index) from the reader; this is a
            // best-effort detector, so any failure safely reports "no Z/M" rather than throwing.
            return (false, false);
        }
    }

    public (bool HasZ, bool HasM) DetectZM(Memory<byte> wkb)
    {
        if (wkb.Length == 0)
        {
            return (false, false);
        }

        return DetectZM(wkb.ToArray());
    }

    public string? ConvertWkbToGeoJson(byte[]? wkb)
    {
        if (wkb == null || wkb.Length == 0)
        {
            return null;
        }

        try
        {
            var geometry = new BoundedWkbReader().Read(wkb);
            if (geometry == null)
            {
                return null;
            }

            var processed = GeometryOutputProcessor.ApplyLimits(geometry, _geometryLimits);
            return processed == null ? null : RingWindingNormalizer.WriteGeoJson(NewGeoJsonWriter(), processed);
        }
        catch (Exception ex) when (ex is ParseException or FormatException or JsonException or ArgumentException)
        {
            throw new ArgumentException("Invalid WKB geometry format.", ex);
        }
    }

    public string? ConvertWkbToGeoJson(Memory<byte> wkb)
    {
        if (wkb.Length == 0)
        {
            return null;
        }

        return ConvertWkbToGeoJson(wkb.ToArray());
    }

    public byte[]? ConvertGeoJsonToWkb(string? geoJson, int? srid = null)
        => ConvertGeoJsonToWkb(geoJson, srid, allowContainers: false);

    public byte[]? ConvertGeoJsonToWkb(string? geoJson, int? srid, bool allowContainers)
    {
        if (string.IsNullOrWhiteSpace(geoJson))
        {
            return null;
        }

        ValidateInputGeometryTextSize(geoJson);

        try
        {
            var geometry = ReadGeoJsonGeometry(geoJson, srid, allowContainers);
            if (geometry == null)
            {
                return null;
            }

            if (geometry.IsEmpty)
            {
                throw new JsonException("GeoJSON geometry cannot be empty.");
            }

            ValidateInputGeometryComplexity(geometry);

            if (srid.HasValue && srid.Value > 0)
            {
                geometry.SRID = srid.Value;
            }

            var (hasZ, hasM) = DetectZMFromGeometry(geometry);
            var writer = new WKBWriter(
                ByteOrder.LittleEndian,
                handleSRID: srid.HasValue && srid.Value > 0,
                emitZ: hasZ,
                emitM: hasM);

            return writer.Write(geometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException or JsonException or Newtonsoft.Json.JsonReaderException)
        {
            throw new ArgumentException("Invalid GeoJSON format.", ex);
        }
    }

    private static Geometry? ReadGeoJsonGeometry(string geoJson, int? srid, bool allowContainers)
    {
        using var document = JsonDocument.Parse(geoJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("type", out var typeElement)
            || typeElement.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("GeoJSON must declare a string type.");
        }

        var reader = NewGeoJsonReader();
        return typeElement.GetString() switch
        {
            "Feature" when allowContainers => ReadFeatureGeometry(root, reader),
            "FeatureCollection" when allowContainers => ReadFeatureCollectionGeometry(root, reader, srid),
            "Feature" or "FeatureCollection" => throw new JsonException(
                "GeoJSON containers are not valid for this geometry-only field."),
            _ => reader.Read<Geometry>(root.GetRawText())
        };
    }

    private static Geometry ReadFeatureGeometry(JsonElement feature, GeoJsonReader reader)
    {
        if (feature.ValueKind != JsonValueKind.Object
            || !feature.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || !string.Equals(type.GetString(), "Feature", StringComparison.Ordinal)
            || !feature.TryGetProperty("geometry", out var geometry)
            || geometry.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new JsonException("GeoJSON Feature must contain a geometry.");
        }

        return reader.Read<Geometry>(geometry.GetRawText())
            ?? throw new JsonException("GeoJSON Feature geometry is invalid.");
    }

    private static GeometryCollection ReadFeatureCollectionGeometry(
        JsonElement collection,
        GeoJsonReader reader,
        int? srid)
    {
        if (!collection.TryGetProperty("features", out var features)
            || features.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON FeatureCollection must contain a features array.");
        }

        var geometries = features.EnumerateArray()
            .Select(feature => ReadFeatureGeometry(feature, reader))
            .ToArray();
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: srid ?? 0);
        return factory.CreateGeometryCollection(geometries);
    }

    public byte[]? ConvertWktToWkb(string? wkt, int? srid = null)
    {
        if (string.IsNullOrWhiteSpace(wkt))
        {
            return null;
        }

        ValidateInputGeometryTextSize(wkt);
        BoundedGeometryNestingGuard.EnsureWktNestingDepth(wkt, "WKT geometry");

        try
        {
            var geometry = NewWktReader().Read(wkt);
            ValidateInputGeometryComplexity(geometry);
            if (geometry == null)
            {
                return null;
            }

            if (srid.HasValue && srid.Value > 0)
            {
                geometry.SRID = srid.Value;
            }

            var (hasZ, hasM) = DetectZMFromGeometry(geometry);
            var writer = new WKBWriter(
                ByteOrder.LittleEndian,
                handleSRID: srid.HasValue && srid.Value > 0,
                emitZ: hasZ,
                emitM: hasM);

            return writer.Write(geometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            throw new ArgumentException("Invalid WKT format.", ex);
        }
    }

    public GeometryInfo? GetGeometryInfo(byte[]? wkb)
    {
        if (wkb == null || wkb.Length == 0)
        {
            return null;
        }

        try
        {
            var geometry = new BoundedWkbReader().Read(wkb);
            if (geometry == null)
            {
                return null;
            }

            var (hasZ, hasM) = DetectZMFromGeometry(geometry);

            return new GeometryInfo
            {
                GeometryType = geometry.GeometryType,
                VertexCount = geometry.NumPoints,
                RingCount = CountRings(geometry),
                WkbSize = wkb.Length,
                HasZ = hasZ,
                HasM = hasM,
                Srid = geometry.SRID > 0 ? geometry.SRID : null
            };
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Intentional: same rationale as DetectZM(byte[]?) above — malformed WKB can surface
            // as varied exception types, and this accessor's contract is to return null rather
            // than throw when geometry info cannot be determined.
            return null;
        }
    }

    internal static (bool HasZ, bool HasM) DetectZMFromGeometry(Geometry? geometry)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return (false, false);
        }
        var hasZ = false;
        var hasM = false;

        foreach (var sequence in EnumerateCoordinateSequences(geometry))
        {
            for (var i = 0; i < sequence.Count; i++)
            {
                if (!hasZ && !double.IsNaN(sequence.GetOrdinate(i, Ordinate.Z)))
                {
                    hasZ = true;
                }

                if (!hasM && !double.IsNaN(sequence.GetOrdinate(i, Ordinate.M)))
                {
                    hasM = true;
                }

                if (hasZ && hasM)
                {
                    return (true, true);
                }
            }
        }

        return (hasZ, hasM);
    }

    private static IEnumerable<CoordinateSequence> EnumerateCoordinateSequences(Geometry geometry)
    {
        if (geometry.IsEmpty)
        {
            yield break;
        }

        switch (geometry)
        {
            case Point point:
                yield return point.CoordinateSequence;
                yield break;
            case LineString lineString:
                yield return lineString.CoordinateSequence;
                yield break;
            case Polygon polygon:
                if (polygon.ExteriorRing != null && !polygon.ExteriorRing.IsEmpty)
                {
                    yield return polygon.ExteriorRing.CoordinateSequence;
                }

                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    var interiorRing = polygon.GetInteriorRingN(i);
                    if (interiorRing != null && !interiorRing.IsEmpty)
                    {
                        yield return interiorRing.CoordinateSequence;
                    }
                }

                yield break;
            case GeometryCollection collection:
                for (var i = 0; i < collection.NumGeometries; i++)
                {
                    foreach (var sequence in EnumerateCoordinateSequences(collection.GetGeometryN(i)))
                    {
                        yield return sequence;
                    }
                }
                yield break;
        }
    }

    private void ValidateInputGeometryTextSize(string geometryText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(geometryText);

        var maxInputBytes = ResolveMaxInputGeometryBytes();
        if (maxInputBytes > 0 && Encoding.UTF8.GetByteCount(geometryText) > maxInputBytes)
        {
            throw new ArgumentException("Geometry payload exceeds the configured maximum size.");
        }
    }

    private void ValidateInputGeometryComplexity(Geometry? geometry)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return;
        }

        var maxVertices = ResolveMaxVertices();
        if (maxVertices > 0 && geometry.NumPoints > maxVertices)
        {
            throw new GeometryLimitExceededException(
                GeometryLimitExceededException.TooManyVerticesMessage(geometry.NumPoints, maxVertices));
        }

        var maxRings = _validationOptions.MaxRings;
        if (maxRings > 0 && CountRings(geometry) is var ringCount && ringCount > maxRings)
        {
            throw new GeometryLimitExceededException(
                GeometryLimitExceededException.TooManyRingsMessage(ringCount, maxRings));
        }
    }

    private int ResolveMaxInputGeometryBytes()
    {
        var candidates = new List<long>(2);
        if (_geometryLimits.MaxGeometrySize > 0)
        {
            candidates.Add(_geometryLimits.MaxGeometrySize);
        }

        if (_validationOptions.MaxWkbSize > 0)
        {
            candidates.Add(_validationOptions.MaxWkbSize);
        }

        return candidates.Count == 0 ? 0 : (int)candidates.Min();
    }

    private int ResolveMaxVertices()
    {
        var candidates = new List<int>(2);
        if (_geometryLimits.MaxVerticesPerGeometry > 0)
        {
            candidates.Add(_geometryLimits.MaxVerticesPerGeometry);
        }

        if (_validationOptions.MaxVertices > 0)
        {
            candidates.Add(_validationOptions.MaxVertices);
        }

        return candidates.Count == 0 ? 0 : candidates.Min();
    }

    private static int CountRings(Geometry geometry)
    {
        return geometry switch
        {
            Polygon polygon => 1 + polygon.NumInteriorRings,
            MultiPolygon multiPolygon => Enumerable.Range(0, multiPolygon.NumGeometries)
                .Sum(i => CountRings(multiPolygon.GetGeometryN(i))),
            GeometryCollection collection => Enumerable.Range(0, collection.NumGeometries)
                .Sum(i => CountRings(collection.GetGeometryN(i))),
            _ => 0
        };
    }
}
