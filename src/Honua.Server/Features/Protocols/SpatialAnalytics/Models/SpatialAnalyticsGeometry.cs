// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Server.Features.Protocols.SpatialAnalytics.Models;

internal sealed record SpatialAnalyticsGeometry
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("coordinates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(SpatialAnalyticsRawJsonConverter))]
    public string? CoordinatesJson { get; init; }

    [JsonPropertyName("geometries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(SpatialAnalyticsRawJsonConverter))]
    public string? GeometriesJson { get; init; }

    internal static SpatialAnalyticsGeometry? ExtractGeoJson(
        Dictionary<string, object?> properties,
        string key)
    {
        if (!properties.TryGetValue(key, out var raw) || raw is not string geoJsonStr)
        {
            return null;
        }

        properties.Remove(key);
        try
        {
            using var doc = JsonDocument.Parse(geoJsonStr);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                properties[key] = geoJsonStr;
                return null;
            }

            var root = doc.RootElement;
            return new SpatialAnalyticsGeometry
            {
                Type = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                    ? typeEl.GetString() ?? "Point"
                    : "Point",
                CoordinatesJson = root.TryGetProperty("coordinates", out var coords) ? coords.GetRawText() : null,
                GeometriesJson = root.TryGetProperty("geometries", out var geometries) ? geometries.GetRawText() : null
            };
        }
        catch (JsonException)
        {
            properties[key] = geoJsonStr;
            return null;
        }
    }
}

internal sealed class SpatialAnalyticsRawJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteRawValue(value);
    }
}
