// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Io.Export.Writers;

internal static class GeoJsonExportWriter
{
    private const int FlushInterval = 32;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false
    };

    public static async Task<int> WriteAsync(
        Stream output,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(fields);

        await using var writer = new Utf8JsonWriter(output, WriterOptions);

        // RFC 7946 §4 fixes GeoJSON coordinates to WGS 84 and forbids the deprecated crs member.
        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");
        writer.WriteStartArray("features");

        var rowCount = 0;
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            WriteFeature(writer, feature, fields);

            if (++rowCount % FlushInterval == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return rowCount;
    }

    private static void WriteFeature(Utf8JsonWriter writer, Feature feature, ExportField[] fields)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Feature");
        writer.WriteNumber("id", feature.Id);

        writer.WritePropertyName("geometry");
        WriteGeometry(writer, feature.Geometry);

        writer.WriteStartObject("properties");
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            writer.WritePropertyName(field.Name);
            feature.Attributes.TryGetValue(field.Name, out var value);
            WritePropertyValue(writer, value, field.Type);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteGeometry(Utf8JsonWriter writer, byte[]? wkb)
    {
        if (wkb is null || wkb.Length == 0)
        {
            writer.WriteNullValue();
            return;
        }

        var geometry = WkbReaderCache.Get().Read(wkb);
        WriteGeometryValue(writer, geometry);
    }

    private static void WriteGeometryValue(Utf8JsonWriter writer, Geometry geometry)
    {
        switch (geometry)
        {
            case Point point:
                WritePoint(writer, point);
                return;
            case LineString lineString:
                WriteLineString(writer, lineString);
                return;
            case Polygon polygon:
                WritePolygon(writer, polygon);
                return;
            case MultiPoint multiPoint:
                WriteMultiPoint(writer, multiPoint);
                return;
            case MultiLineString multiLineString:
                WriteMultiLineString(writer, multiLineString);
                return;
            case MultiPolygon multiPolygon:
                WriteMultiPolygon(writer, multiPolygon);
                return;
            case GeometryCollection collection:
                WriteGeometryCollection(writer, collection);
                return;
            default:
                throw new NotSupportedException($"Unsupported geometry type '{geometry.GetType().Name}'.");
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
            WriteCoordinate(writer, point.CoordinateSequence, 0);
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
                WriteCoordinate(writer, point.CoordinateSequence, 0);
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
        writer.WriteStartArray("geometries");
        for (var i = 0; i < collection.NumGeometries; i++)
        {
            WriteGeometryValue(writer, collection.GetGeometryN(i));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WritePolygonRings(Utf8JsonWriter writer, Polygon polygon)
    {
        writer.WriteStartArray();
        if (!polygon.IsEmpty)
        {
            // RFC 7946 §3.1.6: exterior rings are counter-clockwise, interior rings are clockwise.
            WriteOrientedRing(writer, polygon.ExteriorRing.CoordinateSequence, expectCcw: true);
            for (var i = 0; i < polygon.NumInteriorRings; i++)
            {
                WriteOrientedRing(writer, polygon.GetInteriorRingN(i).CoordinateSequence, expectCcw: false);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteOrientedRing(Utf8JsonWriter writer, CoordinateSequence sequence, bool expectCcw)
    {
        var reverse = sequence.Count >= 4 && expectCcw != Orientation.IsCCW(sequence);
        WriteCoordinateSequence(writer, sequence, reverse ? -1 : 1);
    }

    private static void WriteCoordinateSequence(Utf8JsonWriter writer, CoordinateSequence sequence, int step = 1)
    {
        writer.WriteStartArray();
        var start = step > 0 ? 0 : sequence.Count - 1;
        var end = step > 0 ? sequence.Count : -1;
        for (var i = start; i != end; i += step)
        {
            WriteCoordinate(writer, sequence, i);
        }

        writer.WriteEndArray();
    }

    private static void WriteCoordinate(Utf8JsonWriter writer, CoordinateSequence sequence, int index)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(sequence.GetX(index));
        writer.WriteNumberValue(sequence.GetY(index));
        if (sequence.HasZ && double.IsFinite(sequence.GetZ(index)))
        {
            writer.WriteNumberValue(sequence.GetZ(index));
        }

        writer.WriteEndArray();
    }

    private static void WritePropertyValue(Utf8JsonWriter writer, object? value, ExportFieldType fieldType)
    {
        if (value is null or DBNull)
        {
            writer.WriteNullValue();
            return;
        }

        if (TryWriteTypedValue(writer, value, fieldType))
        {
            return;
        }

        WriteFallbackValue(writer, value);
    }

    private static bool TryWriteTypedValue(Utf8JsonWriter writer, object value, ExportFieldType fieldType)
    {
        switch (fieldType)
        {
            case ExportFieldType.Date when StoredTemporalValues.ToUtcInstant(value) is { } day:
                writer.WriteStringValue(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return true;
            case ExportFieldType.DateTime when value is DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                return true;
            case ExportFieldType.DateTime when value is DateTime dt:
                var normalized = dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt;
                writer.WriteStringValue(normalized.ToString("O", CultureInfo.InvariantCulture));
                return true;
            case ExportFieldType.DateTime when StoredTemporalValues.ToUtcInstant(value) is { } instant:
                writer.WriteStringValue(instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                return true;
            case ExportFieldType.Time when value is TimeSpan ts:
                var format = ts.Ticks % TimeSpan.TicksPerSecond == 0 && ts.Days == 0 && ts >= TimeSpan.Zero
                    ? @"hh\:mm\:ss"
                    : "c";
                writer.WriteStringValue(ts.ToString(format, CultureInfo.InvariantCulture));
                return true;
            case ExportFieldType.Double when TryWriteDecimalText(writer, value):
                return true;
            default:
                return false;
        }
    }

    private static bool TryWriteDecimalText(Utf8JsonWriter writer, object value)
    {
        var text = value switch
        {
            string stringValue => stringValue,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
        if (text is null)
        {
            return false;
        }

        if (ExactAttributeValues.IsCanonicalDecimalText(text))
        {
            writer.WriteRawValue(text, skipInputValidation: true);
            return true;
        }

        if (ExactAttributeValues.ToFiniteDouble(text) is { } number)
        {
            writer.WriteNumberValue(number);
            return true;
        }

        return false;
    }

    private static void WriteFallbackValue(Utf8JsonWriter writer, object value)
    {
        // Utf8JsonWriter serializes NUL as \u0000 and replaces unpaired surrogates with U+FFFD.
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Undefined }:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                element.WriteTo(writer);
                return;
            case string s:
                writer.WriteStringValue(s);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case int i:
                writer.WriteNumberValue(i);
                return;
            case long l:
                writer.WriteNumberValue(l);
                return;
            case double d:
                WriteFiniteOrNull(writer, d);
                return;
            case float f:
                WriteFiniteOrNull(writer, f);
                return;
            case decimal dec:
                writer.WriteNumberValue(dec);
                return;
            case short s16:
                writer.WriteNumberValue(s16);
                return;
            case byte u8:
                writer.WriteNumberValue(u8);
                return;
            case sbyte s8:
                writer.WriteNumberValue(s8);
                return;
            case ushort u16:
                writer.WriteNumberValue(u16);
                return;
            case uint u32:
                writer.WriteNumberValue(u32);
                return;
            case ulong u64:
                writer.WriteNumberValue(u64);
                return;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                return;
            case DateOnly dateOnly:
                writer.WriteStringValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case TimeOnly timeOnly:
                writer.WriteStringValue(timeOnly.ToString("O", CultureInfo.InvariantCulture));
                return;
            case Guid guid:
                writer.WriteStringValue(guid);
                return;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                return;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return;
        }
    }

    private static void WriteFiniteOrNull(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }

    private static void WriteFiniteOrNull(Utf8JsonWriter writer, float value)
    {
        if (float.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
