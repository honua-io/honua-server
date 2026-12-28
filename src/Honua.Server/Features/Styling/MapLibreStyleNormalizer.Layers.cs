// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreStyleNormalizer
{
    private static bool TryValidateLayer(
        JsonObject layerObject,
        int index,
        JsonObject sources,
        string honuaSourceId,
        HashSet<string> seenLayerIds,
        out bool usesHonuaSource,
        out string? error)
    {
        usesHonuaSource = false;
        error = null;

        if (!TryValidateLayerStructure(
                layerObject,
                index,
                seenLayerIds,
                out var layerId,
                out var layerType,
                out error))
        {
            return false;
        }

        if (string.Equals(layerType, "background", StringComparison.OrdinalIgnoreCase))
        {
            if (layerObject["source"] is not null || layerObject["source-layer"] is not null)
            {
                error = $"MapLibre background layer '{layerId}' must not declare a source.";
                return false;
            }

            return true;
        }

        if (layerObject["source"] is null)
        {
            layerObject["source"] = honuaSourceId;
        }

        var sourceValue = TryGetString(layerObject["source"]);
        if (string.IsNullOrWhiteSpace(sourceValue))
        {
            error = $"MapLibre style layer '{layerId}' must include a non-empty source.";
            return false;
        }

        if (sources[sourceValue] is not JsonObject sourceObject)
        {
            error = $"MapLibre style layer '{layerId}' references undefined source '{sourceValue}'.";
            return false;
        }

        var sourceType = TryGetString(sourceObject["type"]);
        if (string.IsNullOrWhiteSpace(sourceType))
        {
            error = $"MapLibre style source '{sourceValue}' must include a non-empty type.";
            return false;
        }

        if (string.Equals(sourceType, "vector", StringComparison.OrdinalIgnoreCase))
        {
            if (layerObject["source-layer"] is null)
            {
                if (string.Equals(sourceValue, honuaSourceId, StringComparison.OrdinalIgnoreCase))
                {
                    layerObject["source-layer"] = StyleDefaults.SourceLayerName;
                }
                else
                {
                    error = $"MapLibre style layer '{layerId}' must include source-layer for vector source '{sourceValue}'.";
                    return false;
                }
            }

            var sourceLayer = TryGetString(layerObject["source-layer"]);
            if (string.IsNullOrWhiteSpace(sourceLayer))
            {
                error = $"MapLibre style layer '{layerId}' must include a non-empty source-layer for vector source '{sourceValue}'.";
                return false;
            }

            if (string.Equals(sourceValue, honuaSourceId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(sourceLayer, StyleDefaults.SourceLayerName, StringComparison.Ordinal))
            {
                error = $"MapLibre style layer '{layerId}' must use source-layer '{StyleDefaults.SourceLayerName}' for the Honua vector source.";
                return false;
            }
        }
        else if (string.Equals(sourceType, "geojson", StringComparison.OrdinalIgnoreCase))
        {
            if (layerObject["source-layer"] is not null)
            {
                error = $"MapLibre style layer '{layerId}' must not include source-layer for GeoJSON source '{sourceValue}'.";
                return false;
            }
        }
        else
        {
            error = $"MapLibre style layer '{layerId}' type '{layerType}' requires a vector or GeoJSON source, but source '{sourceValue}' is '{sourceType}'.";
            return false;
        }

        usesHonuaSource = string.Equals(sourceValue, honuaSourceId, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static bool TryValidateLayerStructure(
        JsonObject layerObject,
        int index,
        HashSet<string> seenLayerIds,
        out string layerId,
        out string layerType,
        out string? error)
    {
        layerId = TryGetString(layerObject["id"]) ?? string.Empty;
        layerType = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(layerId))
        {
            error = $"MapLibre style layer at index {index} must include a non-empty id.";
            return false;
        }

        if (!seenLayerIds.Add(layerId))
        {
            error = $"MapLibre style layer id '{layerId}' is duplicated.";
            return false;
        }

        layerType = TryGetString(layerObject["type"]) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(layerType))
        {
            error = $"MapLibre style layer '{layerId}' must include a non-empty type.";
            return false;
        }

        if (!SupportedLayerTypes.Contains(layerType))
        {
            error = $"MapLibre style layer '{layerId}' uses unsupported type '{layerType}'.";
            return false;
        }

        if (!TryValidateZoomRange(layerObject, layerId, out error))
        {
            return false;
        }

        if (!TryValidatePaint(layerObject["paint"], layerId, layerType, out error)
            || !TryValidateLayout(layerObject["layout"], layerId, layerType, out error))
        {
            return false;
        }

        if (layerObject["filter"] is { } filter
            && (filter is not JsonArray
                || !TryValidateExpression(filter, $"filter for MapLibre style layer '{layerId}'", out error)))
        {
            error ??= $"MapLibre style layer '{layerId}' filter must be an expression array.";
            return false;
        }

        return true;
    }

    private static bool TryValidateZoomRange(JsonObject layerObject, string layerId, out string? error)
    {
        error = null;

        var minZoom = TryReadZoom(layerObject["minzoom"], out var parsedMinZoom) ? parsedMinZoom : (double?)null;
        var maxZoom = TryReadZoom(layerObject["maxzoom"], out var parsedMaxZoom) ? parsedMaxZoom : (double?)null;

        if (layerObject["minzoom"] is not null && minZoom is null)
        {
            error = $"MapLibre style layer '{layerId}' minzoom must be a finite number.";
            return false;
        }

        if (layerObject["maxzoom"] is not null && maxZoom is null)
        {
            error = $"MapLibre style layer '{layerId}' maxzoom must be a finite number.";
            return false;
        }

        if (minZoom is < MinSupportedZoom or > MaxSupportedZoom)
        {
            error = $"MapLibre style layer '{layerId}' minzoom must be between {MinSupportedZoom} and {MaxSupportedZoom}.";
            return false;
        }

        if (maxZoom is < MinSupportedZoom or > MaxSupportedZoom)
        {
            error = $"MapLibre style layer '{layerId}' maxzoom must be between {MinSupportedZoom} and {MaxSupportedZoom}.";
            return false;
        }

        if (minZoom.HasValue && maxZoom.HasValue && minZoom.Value >= maxZoom.Value)
        {
            error = $"MapLibre style layer '{layerId}' minzoom must be less than maxzoom.";
            return false;
        }

        return true;
    }

    private static bool TryReadZoom(JsonNode? node, out double value)
    {
        value = 0;
        if (node is null)
        {
            return false;
        }

        return TryGetFiniteDouble(node, out value);
    }

    private static bool TryValidatePaint(JsonNode? paintNode, string layerId, string layerType, out string? error)
    {
        error = null;
        if (paintNode is null)
        {
            return true;
        }

        if (paintNode is not JsonObject paint)
        {
            error = $"MapLibre style layer '{layerId}' paint must be a JSON object.";
            return false;
        }

        foreach (var property in paint)
        {
            if (!IsSupportedPaintProperty(layerType, property.Key))
            {
                error = $"MapLibre style layer '{layerId}' uses unsupported paint property '{property.Key}'.";
                return false;
            }

            if (!TryValidateStyleProperty(property.Key, property.Value, layerId, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateLayout(JsonNode? layoutNode, string layerId, string layerType, out string? error)
    {
        error = null;
        if (layoutNode is null)
        {
            return true;
        }

        if (layoutNode is not JsonObject layout)
        {
            error = $"MapLibre style layer '{layerId}' layout must be a JSON object.";
            return false;
        }

        foreach (var property in layout)
        {
            if (!IsSupportedLayoutProperty(layerType, property.Key))
            {
                error = $"MapLibre style layer '{layerId}' uses unsupported layout property '{property.Key}'.";
                return false;
            }

            if (!TryValidateStyleProperty(property.Key, property.Value, layerId, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSupportedPaintProperty(string layerType, string property)
        => layerType.ToLowerInvariant() switch
        {
            "background" => property is "background-color" or "background-opacity",
            "circle" => property is "circle-color" or "circle-opacity" or "circle-radius" or "circle-stroke-color" or "circle-stroke-opacity" or "circle-stroke-width",
            "fill" => property is "fill-antialias" or "fill-color" or "fill-opacity" or "fill-outline-color",
            "line" => property is "line-color" or "line-dasharray" or "line-opacity" or "line-width",
            "symbol" => property is "icon-color" or "icon-opacity"
                or "text-color" or "text-opacity"
                or "text-halo-color" or "text-halo-width" or "text-halo-blur",
            _ => false
        };

    private static bool IsSupportedLayoutProperty(string layerType, string property)
        => property == "visibility"
            || (string.Equals(layerType, "line", StringComparison.OrdinalIgnoreCase)
                && property is "line-cap" or "line-join")
            || (string.Equals(layerType, "symbol", StringComparison.OrdinalIgnoreCase)
                && property is "icon-image" or "icon-offset" or "icon-rotate" or "icon-size"
                    or "symbol-placement"
                    or "text-anchor" or "text-field" or "text-font" or "text-offset" or "text-rotate" or "text-size");

    private static bool TryValidateStyleProperty(string property, JsonNode? value, string layerId, out string? error)
    {
        error = null;
        return property switch
        {
            "background-color" or "circle-color" or "circle-stroke-color" or "fill-color" or "fill-outline-color" or "line-color"
                or "icon-color" or "text-color" or "text-halo-color" =>
                TryValidateColorValue(value, property, layerId, out error),

            "background-opacity" or "circle-opacity" or "circle-stroke-opacity" or "fill-opacity" or "line-opacity"
                or "icon-opacity" or "text-opacity" =>
                TryValidateOpacityValue(value, property, layerId, out error),

            "circle-radius" or "circle-stroke-width" or "icon-size" or "line-width"
                or "text-size" or "text-halo-width" or "text-halo-blur" =>
                TryValidateNumberValue(value, property, layerId, allowNegative: false, out error),

            "icon-rotate" or "text-rotate" =>
                TryValidateNumberValue(value, property, layerId, allowNegative: true, out error),

            "fill-antialias" =>
                TryValidateBooleanValue(value, property, layerId, out error),

            "icon-image" or "text-field" =>
                TryValidateStringValue(value, property, layerId, out error),

            "text-font" =>
                TryValidateStringArray(value, property, layerId, out error),

            "line-dasharray" =>
                TryValidateNumberArray(value, property, layerId, requiredLength: null, allowNegative: false, out error),

            "icon-offset" or "text-offset" =>
                TryValidateNumberArray(value, property, layerId, requiredLength: 2, allowNegative: true, out error),

            "visibility" =>
                TryValidateEnumValue(value, property, layerId, ["none", "visible"], out error),

            "symbol-placement" or "text-anchor" =>
                (error = ValidateSymbolPlacementEnum(property, value, layerId)) is null,

            "line-cap" =>
                TryValidateEnumValue(value, property, layerId, ["butt", "round", "square"], out error),

            "line-join" =>
                TryValidateEnumValue(value, property, layerId, ["bevel", "miter", "round"], out error),

            _ => true
        };
    }

    private static string? ValidateSymbolPlacementEnum(string property, JsonNode? value, string layerId)
    {
        string[] allowed = property == "symbol-placement"
            ? ["point", "line", "line-center"]
            : ["center", "left", "right", "top", "bottom", "top-left", "top-right", "bottom-left", "bottom-right"];
        return TryValidateEnumValue(value, property, layerId, allowed, out var error) ? null : error;
    }
}
