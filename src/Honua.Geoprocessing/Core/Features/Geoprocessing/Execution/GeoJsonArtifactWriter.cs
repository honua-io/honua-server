// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Geometries;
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
        => GeoJsonGeometryWriter.Write(writer, geometry);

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

        WriteNestedAttributes(writer, attributes, static (_, _) => false);
    }

    internal static void WriteAttributeValue(Utf8JsonWriter writer, object? value)
        => WriteAttributeValue(writer, value, static (_, _) => false);

    // tryWriteReal decides how floating-point values are written, at every nesting level.
    internal static void WriteAttributeValue(
        Utf8JsonWriter writer,
        object? value,
        Func<Utf8JsonWriter, object, bool> tryWriteReal)
    {
        if (value is null or DBNull)
        {
            writer.WriteNullValue();
            return;
        }

        if (tryWriteReal(writer, value) || TryWritePrimitiveAttribute(writer, value))
        {
            return;
        }

        switch (value)
        {
            case JsonElement jsonElement: jsonElement.WriteTo(writer); break;
            case JsonNode jsonNode: jsonNode.WriteTo(writer); break;
            case IAttributesTable nestedTable: WriteNestedAttributes(writer, nestedTable, tryWriteReal); break;
            case IDictionary dictionary: WriteDictionary(writer, dictionary, tryWriteReal); break;
            case IEnumerable enumerable: WriteEnumerable(writer, enumerable, tryWriteReal); break;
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

    private static void WriteNestedAttributes(
        Utf8JsonWriter writer,
        IAttributesTable table,
        Func<Utf8JsonWriter, object, bool> tryWriteReal)
    {
        writer.WriteStartObject();
        foreach (var name in table.GetNames())
        {
            writer.WritePropertyName(name);
            WriteAttributeValue(writer, table.GetOptionalValue(name), tryWriteReal);
        }

        writer.WriteEndObject();
    }

    private static void WriteDictionary(
        Utf8JsonWriter writer,
        IDictionary dictionary,
        Func<Utf8JsonWriter, object, bool> tryWriteReal)
    {
        writer.WriteStartObject();
        foreach (DictionaryEntry entry in dictionary)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
            writer.WritePropertyName(key);
            WriteAttributeValue(writer, entry.Value, tryWriteReal);
        }

        writer.WriteEndObject();
    }

    private static void WriteEnumerable(
        Utf8JsonWriter writer,
        IEnumerable enumerable,
        Func<Utf8JsonWriter, object, bool> tryWriteReal)
    {
        writer.WriteStartArray();
        foreach (var item in enumerable)
        {
            WriteAttributeValue(writer, item, tryWriteReal);
        }

        writer.WriteEndArray();
    }
}
