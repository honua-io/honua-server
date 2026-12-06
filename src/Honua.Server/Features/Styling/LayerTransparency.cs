// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

// GeoServices drawingInfo.transparency (0-100) fades the whole layer; MapLibre has no layer-level
// opacity, so every opacity paint property of every produced layer carries it.
internal static class LayerTransparency
{
    private const double MaxTransparency = 100d;

    private static readonly Dictionary<string, string[]> OpacityPropertiesByLayerType = new(StringComparer.Ordinal)
    {
        ["fill"] = ["fill-opacity"],
        ["line"] = ["line-opacity"],
        ["circle"] = ["circle-opacity", "circle-stroke-opacity"],
        ["symbol"] = ["icon-opacity", "text-opacity"],
    };

    public static string Apply(string mapLibreStyleJson, JsonElement drawingInfo)
    {
        if (!TryGetLayerOpacity(drawingInfo, out var layerOpacity)
            || JsonNode.Parse(mapLibreStyleJson) is not JsonObject style
            || style["layers"] is not JsonArray layers)
        {
            return mapLibreStyleJson;
        }

        foreach (var layer in layers.OfType<JsonObject>())
        {
            if (layer["type"] is not JsonValue typeValue
                || !typeValue.TryGetValue<string>(out var layerType)
                || !OpacityPropertiesByLayerType.TryGetValue(layerType, out var opacityProperties))
            {
                continue;
            }

            if (layer["paint"] is not JsonObject paint)
            {
                paint = [];
                layer["paint"] = paint;
            }

            foreach (var property in opacityProperties)
            {
                paint[property] = Scale(paint[property], layerOpacity);
            }
        }

        return style.ToJsonString();
    }

    private static bool TryGetLayerOpacity(JsonElement drawingInfo, out double layerOpacity)
    {
        layerOpacity = 1d;
        if (drawingInfo.ValueKind != JsonValueKind.Object
            || !drawingInfo.TryGetProperty("transparency", out var transparencyElement)
            || !StyleParsingHelpers.TryGetDouble(transparencyElement, out var transparency)
            || !(transparency > 0d))
        {
            return false;
        }

        layerOpacity = 1d - (Math.Min(transparency, MaxTransparency) / MaxTransparency);
        return true;
    }

    private static JsonNode Scale(JsonNode? opacity, double layerOpacity)
        => opacity switch
        {
            null => JsonValue.Create(layerOpacity),
            JsonValue value when value.TryGetValue<double>(out var number) => JsonValue.Create(number * layerOpacity),
            _ => new JsonArray("*", opacity.DeepClone(), layerOpacity),
        };
}
