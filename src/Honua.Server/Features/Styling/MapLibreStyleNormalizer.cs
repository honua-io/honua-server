// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreStyleNormalizer
{
    private const int MinSupportedZoom = 0;
    private const int MaxSupportedZoom = 24;

    private static readonly HashSet<string> SupportedLayerTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "background",
        "circle",
        "fill",
        "line",
        "symbol"
    };

    private static readonly HashSet<string> ExpressionOperators = new(StringComparer.Ordinal)
    {
        "!",
        "!=",
        "<",
        "<=",
        "==",
        ">",
        ">=",
        "+",
        "-",
        "*",
        "/",
        "all",
        "any",
        "case",
        "coalesce",
        "concat",
        "downcase",
        "get",
        "has",
        "in",
        "index-of",
        "interpolate",
        "length",
        "literal",
        "match",
        "slice",
        "step",
        "to-number",
        "to-string",
        "typeof"
    };

    private static readonly HashSet<string> SupportedLayerProperties = new(StringComparer.Ordinal)
    {
        "id",
        "type",
        "metadata",
        "source",
        "source-layer",
        "minzoom",
        "maxzoom",
        "filter",
        "layout",
        "paint"
    };

    private static readonly string[] HueUnitSuffixes = ["deg", "grad", "rad", "turn"];

    public static bool TryNormalize(
        JsonElement style,
        StyleLayerDescriptor layer,
        out string normalizedJson,
        out string? error)
    {
        normalizedJson = string.Empty;
        error = null;

        if (style.ValueKind != JsonValueKind.Object)
        {
            error = "MapLibre style must be a JSON object.";
            return false;
        }

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(style.GetRawText());
        }
        catch (JsonException)
        {
            error = "MapLibre style is not valid JSON.";
            return false;
        }

        if (rootNode is not JsonObject root)
        {
            error = "MapLibre style must be a JSON object.";
            return false;
        }

        if (!TryGetVersion(root, out var version))
        {
            error = "MapLibre style must include a version number.";
            return false;
        }

        if (version != 8)
        {
            error = "MapLibre style version must be 8.";
            return false;
        }

        if (root["layers"] is not JsonArray layers || layers.Count == 0)
        {
            error = "MapLibre style must include at least one layer.";
            return false;
        }

        if (root["sources"] is not null && root["sources"] is not JsonObject)
        {
            error = "MapLibre style sources must be a JSON object.";
            return false;
        }

        var sources = root["sources"] as JsonObject ?? new JsonObject();
        root["sources"] = sources;

        var sourceId = StyleDefaults.GetSourceId(layer);
        sources[sourceId] = BuildSourceNode(layer.Id);

        var hasLayerSource = false;
        var seenLayerIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < layers.Count; index++)
        {
            var layerNode = layers[index];
            if (layerNode is not JsonObject layerObject)
            {
                error = $"MapLibre style layer at index {index} must be a JSON object.";
                return false;
            }

            if (!TryValidateLayer(
                    layerObject,
                    index,
                    sources,
                    sourceId,
                    seenLayerIds,
                    out var usesHonuaSource,
                    out error))
            {
                return false;
            }

            hasLayerSource |= usesHonuaSource;
        }

        if (!hasLayerSource)
        {
            error = "MapLibre style must include a layer using the Honua tile source.";
            return false;
        }

        normalizedJson = root.ToJsonString();
        return true;
    }

    public static bool TryValidateStandalone(JsonElement style, out string? error)
    {
        error = null;
        if (style.ValueKind != JsonValueKind.Object)
        {
            error = "MapLibre style must be a JSON object.";
            return false;
        }

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(style.GetRawText());
        }
        catch (JsonException)
        {
            error = "MapLibre style is not valid JSON.";
            return false;
        }

        if (rootNode is not JsonObject root)
        {
            error = "MapLibre style must be a JSON object.";
            return false;
        }

        if (root["version"] is not JsonValue versionValue
            || versionValue.GetValueKind() != JsonValueKind.Number
            || !TryGetVersion(root, out var version)
            || version != 8)
        {
            error = "MapLibre style must include version 8.";
            return false;
        }

        if (root["layers"] is not JsonArray layers || layers.Count == 0)
        {
            error = "MapLibre style must include at least one layer.";
            return false;
        }

        if (root["sources"] is not null && root["sources"] is not JsonObject)
        {
            error = "MapLibre style sources must be a JSON object.";
            return false;
        }

        var sources = root["sources"] as JsonObject ?? new JsonObject();
        var seenLayerIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < layers.Count; index++)
        {
            if (layers[index] is not JsonObject layerObject)
            {
                error = $"MapLibre style layer at index {index} must be a JSON object.";
                return false;
            }

            foreach (var property in layerObject)
            {
                if (!SupportedLayerProperties.Contains(property.Key))
                {
                    error = $"MapLibre style layer at index {index} contains unsupported property '{property.Key}'.";
                    return false;
                }
            }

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

                continue;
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
            if (string.Equals(sourceType, "vector", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(TryGetString(layerObject["source-layer"])))
                {
                    error = $"MapLibre style layer '{layerId}' must include a non-empty source-layer for vector source '{sourceValue}'.";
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
                error = $"MapLibre style layer '{layerId}' requires a vector or GeoJSON source, but source '{sourceValue}' is '{sourceType}'.";
                return false;
            }
        }

        return true;
    }

}
