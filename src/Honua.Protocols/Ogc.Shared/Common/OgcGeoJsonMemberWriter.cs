// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.Ogc.Common;

// The protocol supplies the feature ID, links and collection envelope.
internal readonly struct OgcGeoJsonMemberWriter
{
    internal required AxisOrder AxisOrder { get; init; }
    internal required OgcFeaturesGeometryServices GeometryServices { get; init; }
    internal required JsonTypeInfo<SimpleGeoJsonGeometry> GeometryType { get; init; }
    internal required JsonTypeInfo<object> ValueType { get; init; }

    internal void Write(
        Utf8JsonWriter writer,
        Feature feature,
        GeoJsonFeatureBaseBuilder.PropertyWritePlan properties)
    {
        writer.WritePropertyName("geometry");
        WriteGeometry(writer, feature.Geometry);
        writer.WritePropertyName("properties");
        WriteProperties(writer, feature, properties);
    }

    internal void WriteGeometry(Utf8JsonWriter writer, byte[]? wkb)
        => GeometryServices.WriteWkbGeometry(writer, wkb, this);

    private void WriteProperties(
        Utf8JsonWriter writer,
        Feature feature,
        GeoJsonFeatureBaseBuilder.PropertyWritePlan properties)
    {
        writer.WriteStartObject();
        foreach (var field in properties.Fields)
        {
            if (field.Mode == GeoJsonFeatureBaseBuilder.PropertyWriteMode.Convert)
            {
                if (properties.Read(feature, field) is { } property)
                {
                    writer.WritePropertyName(field.JsonName);
                    WriteValue(writer, property.Value, ValueType);
                }
            }
            else if (feature.Attributes.TryGetValue(field.Name, out var value))
            {
                writer.WritePropertyName(field.JsonName);
                WriteAttribute(writer, field.Mode, value);
            }
        }

        if (properties.IdentifierFallback is { } fallback)
        {
            writer.WriteNumber(fallback.JsonName, feature.Id);
        }

        writer.WriteEndObject();
    }

    private void WriteAttribute(Utf8JsonWriter writer, GeoJsonFeatureBaseBuilder.PropertyWriteMode mode, object? value)
    {
        if (mode != GeoJsonFeatureBaseBuilder.PropertyWriteMode.Timestamp ||
            value is null || StoredTemporalValues.ToUtcInstant(value) is not { } utc)
        {
            WriteValue(writer, value, ValueType);
            return;
        }

        // Utf8JsonWriter trims fractional zeros. Preserve all seven digits for subsecond timestamps.
        if (utc.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            writer.WriteStringValue(utc.UtcDateTime);
        }
        else
        {
            writer.WriteStringValue(TemporalExtentHelpers.FormatOgcTemporalValue(utc));
        }
    }

    internal static void WriteValue(Utf8JsonWriter writer, object? value, JsonTypeInfo<object> valueType)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string s:
                writer.WriteStringValue(s);
                return;
            case long l:
                writer.WriteNumberValue(l);
                return;
            case int i:
                writer.WriteNumberValue(i);
                return;
            case double d:
                WriteFiniteOrNull(writer, d);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case JsonElement element:
                element.WriteTo(writer);
                return;
            case decimal dec:
                writer.WriteNumberValue(dec);
                return;
            default:
                WriteFallbackValue(writer, value, valueType);
                return;
        }
    }

    private static void WriteFallbackValue(Utf8JsonWriter writer, object value, JsonTypeInfo<object> valueType)
    {
        switch (value)
        {
            case float f:
                WriteFiniteOrNull(writer, f);
                return;
            case short s16:
                writer.WriteNumberValue(s16);
                return;
            case byte u8:
                writer.WriteNumberValue(u8);
                return;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                return;
            case DateTime dt:
                writer.WriteStringValue(dt);
                return;
            case DateOnly d:
                writer.WriteStringValue(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case Guid g:
                writer.WriteStringValue(g);
                return;
            default:
                JsonSerializer.Serialize(writer, value, valueType);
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
