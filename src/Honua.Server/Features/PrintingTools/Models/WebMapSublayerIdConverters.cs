// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Server.Features.PrintingTools.Models;

// A web map identifies sublayers by number for a map service and by name for a WMS service. Printed
// services number their sublayers, so an identifier that is not a whole number matches none of them
// and reads as null instead of invalidating the rest of the web map.
internal sealed class WebMapSublayerIdConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => ReadId(JsonElement.ParseValue(ref reader));

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value is { } id)
        {
            writer.WriteNumberValue(id);
        }
        else
        {
            writer.WriteNullValue();
        }
    }

    internal static int? ReadId(JsonElement identifier)
        => identifier.ValueKind switch
        {
            JsonValueKind.Number when identifier.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(
                identifier.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
}

internal sealed class WebMapSublayerIdsConverter : JsonConverter<int[]?>
{
    public override int[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("visibleLayers must be an array.");
        }

        return [.. JsonElement.ParseValue(ref reader).EnumerateArray().Select(WebMapSublayerIdConverter.ReadId).OfType<int>()];
    }

    public override void Write(Utf8JsonWriter writer, int[]? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (var id in value)
        {
            writer.WriteNumberValue(id);
        }

        writer.WriteEndArray();
    }
}
