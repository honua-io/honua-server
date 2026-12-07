// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Infrastructure.Geometries;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.Ogc.Common;

internal sealed partial class OgcFeaturesGeometryServices
{
    private readonly IGeometryService _geometryService;
    private readonly ICoordinateTransformService _coordinateTransformService;
    private readonly GeometryLimits _geometryLimits;

    // Registered scoped (per-request) and invoked sequentially within a request, so a single
    // reused GeoJsonWriter and WKBReader are safe and avoids allocating one per feature conversion (PA-101).
    private readonly GeoJsonWriter _geoJsonWriter = new()
    {
        RingOrientationOption = RingOrientationOption.DoNotModify
    };
    private readonly WKBReader _wkbReader = new();

    public OgcFeaturesGeometryServices(
        IGeometryService geometryService,
        ICoordinateTransformService coordinateTransformService,
        IOptions<LimitsOptions> limitsOptions)
    {
        _geometryService = geometryService ?? throw new ArgumentNullException(nameof(geometryService));
        _coordinateTransformService = coordinateTransformService ?? throw new ArgumentNullException(nameof(coordinateTransformService));
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
    }

    public bool CanUsePreformattedGeoJson => _geometryLimits.SimplifyTolerance is not > 0;

    internal sealed class WkbCreationResult
    {
        public bool IsSuccess { get; init; }
        public byte[]? Wkb { get; init; }
        public string? ErrorMessage { get; init; }

        public static WkbCreationResult Success(byte[] wkb) => new() { IsSuccess = true, Wkb = wkb };
        public static WkbCreationResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private readonly record struct WkbPoint2D(double X, double Y);

    public bool TryWriteWkbPoint(Utf8JsonWriter writer, byte[]? wkb, AxisOrder axisOrder)
    {
        if (wkb is null || wkb.Length == 0)
        {
            writer.WriteNullValue();
            return true;
        }

        if (_geometryLimits.SimplifyTolerance is > 0 || Read2DWkbPoint(wkb) is not { } point)
        {
            return false;
        }

        var x = point.X;
        var y = point.Y;
        if (_geometryLimits.MaxCoordinatePrecision >= 0)
        {
            var precision = Math.Clamp(_geometryLimits.MaxCoordinatePrecision, 0, 15);
            x = Math.Round(x, precision, MidpointRounding.AwayFromZero);
            y = Math.Round(y, precision, MidpointRounding.AwayFromZero);
        }

        var first = axisOrder == AxisOrder.NorthEast ? y : x;
        var second = axisOrder == AxisOrder.NorthEast ? x : y;
        writer.WriteStartObject();
        writer.WriteString("type", "Point");
        writer.WriteStartArray("coordinates");
        writer.WriteNumberValue(first);
        writer.WriteNumberValue(second);
        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    private static WkbPoint2D? Read2DWkbPoint(ReadOnlySpan<byte> wkb)
    {
        if (wkb.Length != 21)
        {
            return null;
        }

        var byteOrder = wkb[0];
        if (byteOrder is not (0 or 1))
        {
            return null;
        }

        var isLittleEndian = byteOrder == 1;
        var typeCode = isLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(wkb.Slice(1, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(wkb.Slice(1, 4));
        if (typeCode != 1u)
        {
            return null;
        }

        var x = isLittleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(wkb.Slice(5, 8))
            : BinaryPrimitives.ReadDoubleBigEndian(wkb.Slice(5, 8));
        var y = isLittleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(wkb.Slice(13, 8))
            : BinaryPrimitives.ReadDoubleBigEndian(wkb.Slice(13, 8));
        return double.IsFinite(x) && double.IsFinite(y) ? new WkbPoint2D(x, y) : null;
    }

    public SimpleGeoJsonGeometry? ConvertWkbToSimpleGeometry(byte[]? wkb, AxisOrder axisOrder)
    {
        if (wkb == null || wkb.Length == 0)
        {
            return null;
        }

        var geometry = _wkbReader.Read(wkb);
        if (geometry == null)
        {
            return null;
        }

        return ConvertGeometryToSimpleGeometry(geometry, axisOrder);
    }

    public SimpleGeoJsonGeometry? ConvertGeoJsonToSimpleGeometry(string? geoJson, AxisOrder axisOrder)
    {
        if (string.IsNullOrWhiteSpace(geoJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(geoJson);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("type", out var typeElement) &&
                typeElement.ValueKind == JsonValueKind.String)
            {
                var type = typeElement.GetString();
                if (string.IsNullOrWhiteSpace(type))
                {
                    return null;
                }

                var validationResult = OgcGeoJsonGeometryShapeValidator.GetValidationResult(root, type);
                if (validationResult == GeometryShapeValidationResult.Invalid)
                {
                    return null;
                }

                if (validationResult == GeometryShapeValidationResult.Valid &&
                    TryConvertGeoJsonWithoutNts(root, type, axisOrder, out var fastPathGeometry))
                {
                    return fastPathGeometry;
                }
            }

            var reader = new GeoJsonReader();
            var geometry = reader.Read<Geometry>(geoJson);
            if (geometry == null)
            {
                return null;
            }

            return ConvertGeometryToSimpleGeometry(geometry, axisOrder);
        }
        catch (Exception ex) when (ex is ParseException or FormatException or InvalidOperationException or JsonException or Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private bool TryConvertGeoJsonWithoutNts(
        JsonElement root,
        string type,
        AxisOrder axisOrder,
        out SimpleGeoJsonGeometry? geometry)
    {
        geometry = null;

        if (_geometryLimits.SimplifyTolerance is > 0)
        {
            return false;
        }

        var precision = Math.Clamp(_geometryLimits.MaxCoordinatePrecision, 0, 15);
        string? coordinatesJson = null;
        string? geometriesJson = null;

        if (root.TryGetProperty("coordinates", out var coordinatesElement))
        {
            coordinatesJson = RewriteCoordinatesJson(coordinatesElement, axisOrder, precision);
        }

        if (root.TryGetProperty("geometries", out var geometriesElement))
        {
            geometriesJson = RewriteGeometriesJson(geometriesElement, axisOrder, precision);
        }

        geometry = new SimpleGeoJsonGeometry
        {
            Type = type,
            CoordinatesJson = coordinatesJson,
            GeometriesJson = geometriesJson
        };
        return true;
    }

    private static string RewriteCoordinatesJson(
        JsonElement coordinatesElement,
        AxisOrder axisOrder,
        int precision)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        WriteCoordinateNode(writer, coordinatesElement, axisOrder, precision);
        writer.Flush();
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string RewriteGeometriesJson(
        JsonElement geometriesElement,
        AxisOrder axisOrder,
        int precision)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var geometryElement in geometriesElement.EnumerateArray())
        {
            WriteGeometryElement(writer, geometryElement, axisOrder, precision);
        }
        writer.WriteEndArray();
        writer.Flush();
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteGeometryElement(
        Utf8JsonWriter writer,
        JsonElement geometryElement,
        AxisOrder axisOrder,
        int precision)
    {
        writer.WriteStartObject();

        foreach (var property in geometryElement.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (property.NameEquals("coordinates"))
            {
                WriteCoordinateNode(writer, property.Value, axisOrder, precision);
            }
            else if (property.NameEquals("geometries"))
            {
                writer.WriteStartArray();
                foreach (var childGeometry in property.Value.EnumerateArray())
                {
                    WriteGeometryElement(writer, childGeometry, axisOrder, precision);
                }
                writer.WriteEndArray();
            }
            else
            {
                property.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteCoordinateNode(
        Utf8JsonWriter writer,
        JsonElement node,
        AxisOrder axisOrder,
        int precision)
    {
        if (node.ValueKind != JsonValueKind.Array)
        {
            node.WriteTo(writer);
            return;
        }

        if (IsPositionArray(node))
        {
            WritePosition(writer, node, axisOrder, precision);
            return;
        }

        writer.WriteStartArray();
        foreach (var child in node.EnumerateArray())
        {
            WriteCoordinateNode(writer, child, axisOrder, precision);
        }
        writer.WriteEndArray();
    }

    private static bool IsPositionArray(JsonElement node)
    {
        using var enumerator = node.EnumerateArray();
        if (!enumerator.MoveNext())
        {
            return false;
        }

        return enumerator.Current.ValueKind == JsonValueKind.Number;
    }

    private static void WritePosition(
        Utf8JsonWriter writer,
        JsonElement positionElement,
        AxisOrder axisOrder,
        int precision)
    {
        var ordinates = positionElement.EnumerateArray();
        writer.WriteStartArray();
        if (axisOrder == AxisOrder.NorthEast && ReadNextOrdinate(ref ordinates, precision) is double first)
        {
            if (ReadNextOrdinate(ref ordinates, precision) is double second)
            {
                writer.WriteNumberValue(second);
            }
            writer.WriteNumberValue(first);
        }

        while (ReadNextOrdinate(ref ordinates, precision) is double value)
        {
            writer.WriteNumberValue(value);
        }
        writer.WriteEndArray();
    }

    private static double? ReadNextOrdinate(ref JsonElement.ArrayEnumerator ordinates, int precision)
    {
        while (ordinates.MoveNext())
        {
            if (ordinates.Current.ValueKind == JsonValueKind.Number)
            {
                return Math.Round(ordinates.Current.GetDouble(), precision, MidpointRounding.AwayFromZero);
            }
        }
        return null;
    }

    private SimpleGeoJsonGeometry ConvertGeometryToSimpleGeometry(Geometry geometry, AxisOrder axisOrder)
    {
        // Apply simplification/precision limits and right-hand-rule ring normalization in
        // canonical (East, North) space before swapping axes for NorthEast output.
        geometry = GeometryOutputProcessor.ApplyLimitsInPlace(geometry, _geometryLimits) ?? geometry;
        geometry = RingWindingNormalizer.NormalizeToRightHandRule(geometry);

        if (axisOrder == AxisOrder.NorthEast)
        {
            geometry.Apply(new AxisSwapCoordinateFilter());
            geometry.GeometryChanged();
        }

        var geoJson = _geoJsonWriter.Write(geometry);

        using var document = JsonDocument.Parse(geoJson);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString() ?? "Geometry";

        string? coordinatesJson = null;
        string? geometriesJson = null;

        if (root.TryGetProperty("coordinates", out var coordinates))
        {
            coordinatesJson = coordinates.GetRawText();
        }

        if (root.TryGetProperty("geometries", out var geometries))
        {
            geometriesJson = geometries.GetRawText();
        }

        return new SimpleGeoJsonGeometry
        {
            Type = type,
            CoordinatesJson = coordinatesJson,
            GeometriesJson = geometriesJson
        };
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Kept as an instance method to preserve the current geometry service API.")]
    public WkbCreationResult TryCreateWkbFromGeoJson(
        SimpleGeoJsonGeometry geometry,
        int srid,
        AxisOrder axisOrder = AxisOrder.EastNorth)
    {
        var parseResult = TryCreateGeometryFromGeoJson(geometry, srid, axisOrder);
        if (!parseResult.IsSuccess || parseResult.Geometry == null)
        {
            return WkbCreationResult.Failure(parseResult.ErrorMessage ?? "Invalid geometry.");
        }

        return WriteGeometryAsWkb(parseResult.Geometry, srid);
    }

    public async Task<WkbCreationResult> TryCreateWkbFromGeoJsonAsync(
        SimpleGeoJsonGeometry geometry,
        int inputSrid,
        int targetSrid,
        AxisOrder axisOrder = AxisOrder.EastNorth,
        CancellationToken cancellationToken = default)
    {
        var parseResult = TryCreateGeometryFromGeoJson(geometry, inputSrid, axisOrder);
        if (!parseResult.IsSuccess || parseResult.Geometry == null)
        {
            return WkbCreationResult.Failure(parseResult.ErrorMessage ?? "Invalid geometry.");
        }

        var ntsGeometry = parseResult.Geometry;
        if (inputSrid > 0 && targetSrid > 0 && inputSrid != targetSrid)
        {
            ntsGeometry = (Geometry)ntsGeometry.Copy();
            if (!await TryTransformGeometryAsync(ntsGeometry, inputSrid, targetSrid, cancellationToken).ConfigureAwait(false))
            {
                return WkbCreationResult.Failure(
                    $"Unable to transform geometry from SRID {inputSrid} to SRID {targetSrid}.");
            }
        }

        return WriteGeometryAsWkb(ntsGeometry, targetSrid > 0 ? targetSrid : inputSrid);
    }

    public static int CountVertices(Geometry geometry)
    {
        return geometry switch
        {
            Point => 1,
            LineString lineString => lineString.NumPoints,
            Polygon polygon => CountPolygonVertices(polygon),
            MultiPoint multiPoint => multiPoint.NumGeometries,
            MultiLineString multiLineString => multiLineString.Geometries.Cast<LineString>().Sum(ls => ls.NumPoints),
            MultiPolygon multiPolygon => multiPolygon.Geometries.Cast<Polygon>().Sum(CountPolygonVertices),
            GeometryCollection collection => collection.Geometries.Sum(CountVertices),
            _ => 0
        };
    }

    public static (bool hasZ, bool hasM) GetHasZandM(Geometry geometry)
    {
        return Honua.Infrastructure.Services.GeometryService.DetectZMFromGeometry(geometry);
    }

    private async Task<bool> TryTransformGeometryAsync(
        Geometry geometry,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        if (fromSrid == toSrid)
        {
            SetGeometrySridRecursive(geometry, toSrid);
            return true;
        }

        switch (geometry)
        {
            case Point point:
                return await TryTransformCoordinateSequenceAsync(point.CoordinateSequence, point, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case LinearRing linearRing:
                return await TryTransformCoordinateSequenceAsync(linearRing.CoordinateSequence, linearRing, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case LineString lineString:
                return await TryTransformCoordinateSequenceAsync(lineString.CoordinateSequence, lineString, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case Polygon polygon:
                if (!await TryTransformGeometryAsync(polygon.ExteriorRing, fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                for (var index = 0; index < polygon.NumInteriorRings; index++)
                {
                    if (!await TryTransformGeometryAsync(polygon.GetInteriorRingN(index), fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                polygon.SRID = toSrid;
                polygon.GeometryChanged();
                return true;
            case GeometryCollection geometryCollection:
                // Not rewritten with .Where()/.Any(): the predicate is an awaited recursive async
                // call, which synchronous LINQ over IEnumerable cannot express, so the explicit
                // foreach + early return is the clearest form here.
                foreach (Geometry child in geometryCollection.Geometries)
                {
                    switch (await TryTransformGeometryAsync(child, fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                    {
                        case false:
                            return false;
                    }
                }

                geometryCollection.SRID = toSrid;
                geometryCollection.GeometryChanged();
                return true;
            default:
                return false;
        }
    }

    private async Task<bool> TryTransformCoordinateSequenceAsync(
        CoordinateSequence sequence,
        Geometry geometry,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        var count = sequence.Count;
        if (count > 0)
        {
            // Transform the whole sequence in a single batched call instead of awaiting
            // TransformPointAsync per vertex: for SRID pairs without an in-memory fast
            // path the PostGIS-backed service would otherwise issue one database round
            // trip per coordinate on the mutation path.
            var xs = new double[count];
            var ys = new double[count];
            for (var index = 0; index < count; index++)
            {
                xs[index] = sequence.GetX(index);
                ys[index] = sequence.GetY(index);
            }

            var transformed = await _coordinateTransformService.TransformPointsAsync(
                xs,
                ys,
                fromSrid,
                toSrid,
                cancellationToken).ConfigureAwait(false);
            if (!transformed)
            {
                return false;
            }

            for (var index = 0; index < count; index++)
            {
                sequence.SetX(index, xs[index]);
                sequence.SetY(index, ys[index]);
            }
        }

        geometry.SRID = toSrid;
        geometry.GeometryChanged();
        return true;
    }

    private static void SetGeometrySridRecursive(Geometry geometry, int srid)
    {
        geometry.SRID = srid;
        if (geometry is GeometryCollection geometryCollection)
        {
            foreach (Geometry child in geometryCollection.Geometries)
            {
                SetGeometrySridRecursive(child, srid);
            }
        }
    }

    private (bool IsSuccess, Geometry? Geometry, string? ErrorMessage) TryCreateGeometryFromGeoJson(
        SimpleGeoJsonGeometry geometry,
        int srid,
        AxisOrder axisOrder)
    {
        var coordinatesJson = geometry.CoordinatesJson;
        var geometriesJson = geometry.GeometriesJson;

        if (string.IsNullOrWhiteSpace(coordinatesJson) && string.IsNullOrWhiteSpace(geometriesJson))
        {
            return (false, null, "Geometry coordinates are required.");
        }

        var json = coordinatesJson is not null
            ? $"{{\"type\":\"{geometry.Type}\",\"coordinates\":{coordinatesJson}}}"
            : $"{{\"type\":\"{geometry.Type}\",\"geometries\":{geometriesJson}}}";

        try
        {
            if (coordinatesJson is not null && MixesZ(coordinatesJson))
            {
                return (false, null, VertexDimensions.MixedZMessage);
            }

            var converted = _geometryService.ConvertGeoJsonToWkb(RingClosure.CloseGeoJsonRings(json), srid > 0 ? srid : null);
            if (converted == null || converted.Length == 0)
            {
                return (false, null, "Invalid geometry.");
            }

            var reader = new WKBReader();
            var ntsGeometry = reader.Read(converted);
            if (ntsGeometry == null)
            {
                return (false, null, "Invalid geometry.");
            }

            if (axisOrder == AxisOrder.NorthEast)
            {
                ntsGeometry = (Geometry)ntsGeometry.Copy();
                ntsGeometry.Apply(new AxisSwapCoordinateFilter());
                ntsGeometry.GeometryChanged();
            }

            if (srid > 0)
            {
                ntsGeometry.SRID = srid;
            }

            return (true, ntsGeometry, null);
        }
        catch (Exception ex) when (ex is ArgumentException or ParseException or FormatException or JsonException)
        {
            return (false, null, "Invalid geometry.");
        }
    }

    private static bool MixesZ(string coordinatesJson)
    {
        using var coordinates = JsonDocument.Parse(coordinatesJson);
        return VertexDimensions.MixesZ(coordinates.RootElement);
    }

    private static WkbCreationResult WriteGeometryAsWkb(Geometry geometry, int srid)
    {
        if (srid > 0)
        {
            geometry.SRID = srid;
        }

        var (hasZ, hasM) = GetHasZandM(geometry);
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: srid > 0, emitZ: hasZ, emitM: hasM);
        var wkb = writer.Write(geometry);
        return WkbCreationResult.Success(wkb);
    }

    private static int CountPolygonVertices(Polygon polygon)
    {
        var count = polygon.ExteriorRing?.NumPoints ?? 0;
        for (int i = 0; i < polygon.NumInteriorRings; i++)
        {
            count += polygon.GetInteriorRingN(i).NumPoints;
        }
        return count;
    }

}
