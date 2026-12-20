// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;

namespace Honua.Io.Export.Writers;

internal sealed record GeoJsonExportWriteRequest(
    Stream Output,
    IAsyncEnumerable<Feature> Features,
    ExportField[] Fields);

internal static class GeoJsonExportWriter
{
    private const int FlushInterval = 32;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false
    };

    public static async Task<int> WriteAsync(
        GeoJsonExportWriteRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Output);
        ArgumentNullException.ThrowIfNull(request.Features);
        ArgumentNullException.ThrowIfNull(request.Fields);

        await using var writer = new Utf8JsonWriter(request.Output, WriterOptions);

        // RFC 7946 §4 fixes GeoJSON coordinates to WGS 84 and forbids the deprecated crs member.
        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");
        writer.WriteStartArray("features");

        var rowCount = 0;
        await foreach (var feature in request.Features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            WriteFeature(writer, feature, request.Fields);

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
        GeoJsonGeometryWriter.Write(writer, geometry);
    }

    private static void WritePropertyValue(Utf8JsonWriter writer, object? value, ExportFieldType fieldType)
    {
        if (value is null or DBNull)
        {
            writer.WriteNullValue();
            return;
        }

        if (TryWriteTypedValue(writer, value, fieldType)
            || TryWriteNumericValue(writer, value)
            || TryWriteScalarValue(writer, value))
        {
            return;
        }

        writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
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

    private static bool TryWriteNumericValue(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case int i: writer.WriteNumberValue(i); return true;
            case long l: writer.WriteNumberValue(l); return true;
            case double d:
                if (double.IsFinite(d)) writer.WriteNumberValue(d); else writer.WriteNullValue();
                return true;
            case float f:
                if (float.IsFinite(f)) writer.WriteNumberValue(f); else writer.WriteNullValue();
                return true;
            case decimal dec: writer.WriteNumberValue(dec); return true;
            case short s16: writer.WriteNumberValue(s16); return true;
            case byte u8: writer.WriteNumberValue(u8); return true;
            case sbyte s8: writer.WriteNumberValue(s8); return true;
            case ushort u16: writer.WriteNumberValue(u16); return true;
            case uint u32: writer.WriteNumberValue(u32); return true;
            case ulong u64: writer.WriteNumberValue(u64); return true;
            default: return false;
        }
    }

    private static bool TryWriteScalarValue(Utf8JsonWriter writer, object value)
    {
        // Utf8JsonWriter serializes NUL as \u0000 and replaces unpaired surrogates with U+FFFD.
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Undefined }: writer.WriteNullValue(); return true;
            case JsonElement element: element.WriteTo(writer); return true;
            case string s: writer.WriteStringValue(s); return true;
            case bool b: writer.WriteBooleanValue(b); return true;
            case DateTime dt: writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture)); return true;
            case DateTimeOffset dto: writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture)); return true;
            case DateOnly dateOnly: writer.WriteStringValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); return true;
            case TimeOnly timeOnly: writer.WriteStringValue(timeOnly.ToString("O", CultureInfo.InvariantCulture)); return true;
            case Guid guid: writer.WriteStringValue(guid); return true;
            case byte[] bytes: writer.WriteBase64StringValue(bytes); return true;
            default: return false;
        }
    }
}
