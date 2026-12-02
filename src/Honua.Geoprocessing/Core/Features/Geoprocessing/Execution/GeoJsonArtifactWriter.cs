// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed class GeoJsonArtifactWriter
{
    internal static GeoJsonArtifactWriter Shared { get; } = new();

    private GeoJsonArtifactWriter()
    {
    }

    public string Write(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return RenderUtf8(256, writer => WriteGeometry(writer, geometry));
    }

    public string Write(IFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return RenderUtf8(512, writer => Write(writer, feature));
    }

    public string Write(FeatureCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        return RenderUtf8(1024, writer => Write(writer, collection));
    }

    public void Write(Utf8JsonWriter writer, FeatureCollection collection)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(collection);

        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");
        WriteBoundingBox(writer, collection.BoundingBox);
        writer.WritePropertyName("features");
        writer.WriteStartArray();
        foreach (var feature in collection)
        {
            Write(writer, feature);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public void Write(Utf8JsonWriter writer, IFeature feature)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(feature);

        writer.WriteStartObject();
        writer.WriteString("type", "Feature");
        WriteBoundingBox(writer, feature.BoundingBox);
        writer.WritePropertyName("geometry");
        if (feature.Geometry is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            WriteGeometry(writer, feature.Geometry);
        }

        WriteProperties(writer, feature.Attributes);
        writer.WriteEndObject();
    }

    public void Write(Utf8JsonWriter writer, Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(geometry);
        WriteGeometry(writer, geometry);
    }

    private static string RenderUtf8(int initialCapacity, Action<Utf8JsonWriter> writeAction)
    {
        var buffer = new ArrayBufferWriter<byte>(initialCapacity);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writeAction(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteGeometry(Utf8JsonWriter writer, Geometry geometry)
    {
        switch (geometry)
        {
            case Point point: WritePoint(writer, point); return;
            case LineString lineString: WriteLineString(writer, lineString); return;
            case Polygon polygon: WritePolygon(writer, polygon); return;
            case MultiPoint multiPoint: WriteMultiPoint(writer, multiPoint); return;
            case MultiLineString multiLineString: WriteMultiLineString(writer, multiLineString); return;
            case MultiPolygon multiPolygon: WriteMultiPolygon(writer, multiPolygon); return;
            case GeometryCollection collection: WriteGeometryCollection(writer, collection); return;
            default: throw new NotSupportedException($"Unsupported geometry type '{geometry.GetType().Name}'.");
        }
    }

    private static void WritePoint(Utf8JsonWriter writer, Point point)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Point");
        writer.WritePropertyName("coordinates");
        if (point.IsEmpty)
        {
            writer.WriteStartArray();
            writer.WriteEndArray();
        }
        else
        {
            WriteCoordinate(writer, point.Coordinate);
        }

        writer.WriteEndObject();
    }

    private static void WriteLineString(Utf8JsonWriter writer, LineString lineString)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "LineString");
        writer.WritePropertyName("coordinates");
        WriteCoordinateSequence(writer, lineString.CoordinateSequence);
        writer.WriteEndObject();
    }

    private static void WritePolygon(Utf8JsonWriter writer, Polygon polygon)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Polygon");
        writer.WritePropertyName("coordinates");
        WritePolygonRings(writer, polygon);
        writer.WriteEndObject();
    }

    private static void WriteMultiPoint(Utf8JsonWriter writer, MultiPoint multiPoint)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiPoint");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiPoint.NumGeometries; i++)
        {
            var point = (Point)multiPoint.GetGeometryN(i);
            if (!point.IsEmpty)
            {
                WriteCoordinate(writer, point.Coordinate);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMultiLineString(Utf8JsonWriter writer, MultiLineString multiLineString)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiLineString");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiLineString.NumGeometries; i++)
        {
            WriteCoordinateSequence(writer, ((LineString)multiLineString.GetGeometryN(i)).CoordinateSequence);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMultiPolygon(Utf8JsonWriter writer, MultiPolygon multiPolygon)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiPolygon");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            WritePolygonRings(writer, (Polygon)multiPolygon.GetGeometryN(i));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteGeometryCollection(Utf8JsonWriter writer, GeometryCollection collection)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "GeometryCollection");
        writer.WritePropertyName("geometries");
        writer.WriteStartArray();
        for (var i = 0; i < collection.NumGeometries; i++)
        {
            WriteGeometry(writer, collection.GetGeometryN(i));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private enum RingWinding { CounterClockwise, Clockwise }

    private static void WritePolygonRings(Utf8JsonWriter writer, Polygon polygon)
    {
        writer.WriteStartArray();
        if (!polygon.IsEmpty)
        {
            WriteOrientedRing(writer, polygon.ExteriorRing.CoordinateSequence, RingWinding.CounterClockwise);
            for (var i = 0; i < polygon.NumInteriorRings; i++)
            {
                WriteOrientedRing(writer, polygon.GetInteriorRingN(i).CoordinateSequence, RingWinding.Clockwise);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteOrientedRing(Utf8JsonWriter writer, CoordinateSequence sequence, RingWinding expected)
    {
        var reverse = sequence.Count >= 4 && (expected == RingWinding.CounterClockwise) != Orientation.IsCCW(sequence);
        WriteCoordinateSequence(writer, sequence, reverse ? -1 : 1);
    }

    private static void WriteCoordinateSequence(Utf8JsonWriter writer, CoordinateSequence sequence, int step = 1)
    {
        writer.WriteStartArray();
        var hasZ = sequence.HasZ;
        var start = step > 0 ? 0 : sequence.Count - 1;
        var end = step > 0 ? sequence.Count : -1;
        for (var i = start; i != end; i += step)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(sequence.GetX(i));
            writer.WriteNumberValue(sequence.GetY(i));
            if (hasZ && double.IsFinite(sequence.GetZ(i)))
            {
                writer.WriteNumberValue(sequence.GetZ(i));
            }

            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private static void WriteCoordinate(Utf8JsonWriter writer, Coordinate coordinate)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(coordinate.X);
        writer.WriteNumberValue(coordinate.Y);
        if (double.IsFinite(coordinate.Z))
        {
            writer.WriteNumberValue(coordinate.Z);
        }

        writer.WriteEndArray();
    }

    private static void WriteBoundingBox(Utf8JsonWriter writer, Envelope? bbox)
    {
        if (bbox is null || bbox.IsNull)
        {
            return;
        }

        writer.WritePropertyName("bbox");
        writer.WriteStartArray();
        writer.WriteNumberValue(bbox.MinX);
        writer.WriteNumberValue(bbox.MinY);
        writer.WriteNumberValue(bbox.MaxX);
        writer.WriteNumberValue(bbox.MaxY);
        writer.WriteEndArray();
    }

    private static void WriteProperties(Utf8JsonWriter writer, IAttributesTable? attributes)
    {
        writer.WritePropertyName("properties");
        if (attributes is null)
        {
            writer.WriteNullValue();
            return;
        }

        WriteNestedAttributes(writer, attributes);
    }

    internal static void WriteAttributeValue(Utf8JsonWriter writer, object? value)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (TryWritePrimitiveAttribute(writer, value))
        {
            return;
        }

        switch (value)
        {
            case JsonElement jsonElement: jsonElement.WriteTo(writer); break;
            case JsonNode jsonNode: jsonNode.WriteTo(writer); break;
            case IAttributesTable nestedTable: WriteNestedAttributes(writer, nestedTable); break;
            case IDictionary dictionary: WriteDictionary(writer, dictionary); break;
            case IEnumerable enumerable: WriteEnumerable(writer, enumerable); break;
            default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty); break;
        }
    }

    private static bool TryWritePrimitiveAttribute(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string s: writer.WriteStringValue(s); return true;
            case byte[] bytes: writer.WriteBase64StringValue(bytes); return true;
            case bool b: writer.WriteBooleanValue(b); return true;
            case int i: writer.WriteNumberValue(i); return true;
            case long l: writer.WriteNumberValue(l); return true;
            case double d: WriteFiniteDouble(writer, d); return true;
            case float f: WriteFiniteDouble(writer, f); return true;
            case decimal dec: writer.WriteNumberValue(dec); return true;
            case short s16: writer.WriteNumberValue(s16); return true;
            case byte u8: writer.WriteNumberValue(u8); return true;
            case sbyte s8: writer.WriteNumberValue(s8); return true;
            case ushort u16: writer.WriteNumberValue(u16); return true;
            case uint u32: writer.WriteNumberValue(u32); return true;
            case ulong u64: writer.WriteNumberValue(u64); return true;
            case DateTime dt: writer.WriteStringValue(dt); return true;
            case DateTimeOffset dto: writer.WriteStringValue(dto); return true;
            case DateOnly dateOnly: writer.WriteStringValue(dateOnly.ToString("O", CultureInfo.InvariantCulture)); return true;
            case TimeOnly timeOnly: writer.WriteStringValue(timeOnly.ToString("O", CultureInfo.InvariantCulture)); return true;
            case Guid guid: writer.WriteStringValue(guid); return true;
            default: return false;
        }
    }

    private static void WriteFiniteDouble(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
            return;
        }

        writer.WriteNullValue();
    }

    private static void WriteNestedAttributes(Utf8JsonWriter writer, IAttributesTable table)
    {
        writer.WriteStartObject();
        foreach (var name in table.GetNames())
        {
            writer.WritePropertyName(name);
            WriteAttributeValue(writer, table.GetOptionalValue(name));
        }

        writer.WriteEndObject();
    }

    private static void WriteDictionary(Utf8JsonWriter writer, IDictionary dictionary)
    {
        writer.WriteStartObject();
        foreach (DictionaryEntry entry in dictionary)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
            writer.WritePropertyName(key);
            WriteAttributeValue(writer, entry.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteEnumerable(Utf8JsonWriter writer, IEnumerable enumerable)
    {
        writer.WriteStartArray();
        foreach (var item in enumerable)
        {
            WriteAttributeValue(writer, item);
        }

        writer.WriteEndArray();
    }
}
