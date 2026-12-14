// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;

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

    private void WriteGeometry(Utf8JsonWriter writer, byte[]? wkb)
    {
        if (GeometryServices.TryWriteWkbPoint(writer, wkb, AxisOrder))
        {
            return;
        }

        var geometry = GeometryServices.ConvertWkbToSimpleGeometry(wkb, AxisOrder);
        if (geometry is null)
        {
            writer.WriteNullValue();
            return;
        }

        JsonSerializer.Serialize(writer, geometry, GeometryType);
    }

    private void WriteProperties(
        Utf8JsonWriter writer,
        Feature feature,
        GeoJsonFeatureBaseBuilder.PropertyWritePlan properties)
    {
        writer.WriteStartObject();
        foreach (var field in properties.Fields)
        {
            if (properties.Read(feature, field) is { } property)
            {
                writer.WritePropertyName(field.JsonName);
                WriteValue(writer, property.Value, ValueType);
            }
        }

        if (properties.IdentifierFallback is { } fallback)
        {
            writer.WriteNumber(fallback.JsonName, feature.Id);
        }

        writer.WriteEndObject();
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
