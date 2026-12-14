// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

// MapLibre has no slot for a renderer's class labels or for marker shapes other than circles, so a
// drawingInfo converted to the canonical MapLibre style would lose them. The style keeps them in its
// metadata, keyed by class, and the drawingInfo generated back from the style restores them; a class
// the style does not draw has no entry.
internal static class GeoServicesClassSymbology
{
    private const string MetadataKey = "honua:geoservicesSymbology";
    private const string ClassesKey = "classes";
    private const string DefaultKey = "default";
    private const string LabelKey = "label";
    private const string MarkerStyleKey = "markerStyle";
    private const string FieldsKey = "fields";
    private const string MarkerSymbolType = "esriSMS";
    private static readonly string[] RendererFieldProperties = ["field", "field1", "field2", "field3", "normalizationField"];

    public static string Record(string mapLibreStyleJson, JsonElement drawingInfo)
    {
        if (RendererOf(drawingInfo) is not (var renderer, var rendererType)
            || BuildSymbology(renderer, rendererType) is not { Count: > 0 } symbology
            || JsonNode.Parse(mapLibreStyleJson) is not JsonObject style)
        {
            return mapLibreStyleJson;
        }

        if (style["metadata"] is not JsonObject metadata)
        {
            metadata = [];
            style["metadata"] = metadata;
        }

        metadata[MetadataKey] = symbology;
        return style.ToJsonString();
    }

    public static string Restore(string drawingInfoJson, JsonElement? styleMetadata)
    {
        if (styleMetadata is not { ValueKind: JsonValueKind.Object } metadata
            || !metadata.TryGetProperty(MetadataKey, out var symbology)
            || symbology.ValueKind != JsonValueKind.Object
            || JsonNode.Parse(drawingInfoJson) is not JsonObject drawingInfo
            || drawingInfo["renderer"] is not JsonObject renderer)
        {
            return drawingInfoJson;
        }

        var rendererType = StringOf(renderer["type"]);
        RestoreClasses(symbology, renderer, rendererType);
        RestoreDefault(symbology, renderer, rendererType);
        return drawingInfo.ToJsonString();
    }

    private static void RestoreClasses(JsonElement symbology, JsonObject renderer, string? rendererType)
    {
        if (ClassInfosProperty(rendererType) is not { } infosProperty
            || renderer[infosProperty] is not JsonArray infos
            || !symbology.TryGetProperty(ClassesKey, out var classes)
            || classes.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var info in infos.OfType<JsonObject>())
        {
            if (ClassKey(info, rendererType) is { } key
                && classes.TryGetProperty(key, out var authored)
                && authored.ValueKind == JsonValueKind.Object)
            {
                Apply(authored, new SymbolTarget(info, "label", info["symbol"]));
            }
        }
    }

    private static void RestoreDefault(JsonElement symbology, JsonObject renderer, string? rendererType)
    {
        if (!symbology.TryGetProperty(DefaultKey, out var authoredDefault)
            || authoredDefault.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (rendererType == "simple")
        {
            Apply(authoredDefault, new SymbolTarget(renderer, "label", renderer["symbol"]));
        }
        else if (renderer["defaultSymbol"] is JsonObject)
        {
            Apply(authoredDefault, new SymbolTarget(renderer, "defaultLabel", renderer["defaultSymbol"]));
        }
    }

    private static JsonObject? BuildSymbology(JsonElement renderer, string rendererType)
    {
        var symbology = new JsonObject();
        if (DescribeClasses(renderer, rendererType) is { Count: > 0 } classes)
        {
            symbology[ClassesKey] = classes;
        }

        var defaultDescription = rendererType == "simple"
            ? Describe(renderer, "label", renderer.TryGetProperty("symbol", out var simpleSymbol) ? simpleSymbol : default)
            : Describe(renderer, "defaultLabel", renderer.TryGetProperty("defaultSymbol", out var defaultSymbol) ? defaultSymbol : default);
        if (defaultDescription is not null)
        {
            symbology[DefaultKey] = defaultDescription;
        }

        // The class values belong to these fields, so a caller from whom one is withheld gets the
        // style without this metadata, as it gets the style without the expressions that read it.
        if (symbology.Count > 0 && ClassifiedFields(renderer) is { Count: > 0 } fields)
        {
            symbology[FieldsKey] = fields;
        }

        return symbology;
    }

    private static JsonObject DescribeClasses(JsonElement renderer, string rendererType)
    {
        var classes = new JsonObject();
        if (ClassInfosProperty(rendererType) is not { } infosProperty
            || !renderer.TryGetProperty(infosProperty, out var infos)
            || infos.ValueKind != JsonValueKind.Array)
        {
            return classes;
        }

        foreach (var info in infos.EnumerateArray())
        {
            if (ClassKey(info, rendererType) is { } key
                && Describe(info, "label", info.TryGetProperty("symbol", out var symbol) ? symbol : default) is { } described)
            {
                classes[key] = described;
            }
        }

        return classes;
    }

    private static JsonArray ClassifiedFields(JsonElement renderer)
        => new(RendererFieldProperties
            .Select(property => renderer.TryGetProperty(property, out var field) && field.ValueKind == JsonValueKind.String
                ? field.GetString()
                : null)
            .Where(field => !string.IsNullOrEmpty(field))
            .Select(field => (JsonNode?)JsonValue.Create(field))
            .ToArray());

    private static JsonObject? Describe(JsonElement owner, string labelProperty, JsonElement symbol)
    {
        var description = new JsonObject();
        if (owner.ValueKind == JsonValueKind.Object
            && owner.TryGetProperty(labelProperty, out var label)
            && label.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(label.GetString()))
        {
            description[LabelKey] = label.GetString();
        }

        if (symbol.ValueKind == JsonValueKind.Object
            && symbol.TryGetProperty("type", out var symbolType)
            && symbolType.ValueKind == JsonValueKind.String
            && symbolType.GetString() == MarkerSymbolType
            && symbol.TryGetProperty("style", out var markerStyle)
            && markerStyle.ValueKind == JsonValueKind.String)
        {
            description[MarkerStyleKey] = markerStyle.GetString();
        }

        return description.Count > 0 ? description : null;
    }

    private sealed record SymbolTarget(JsonObject Owner, string LabelProperty, JsonNode? Symbol);

    private static void Apply(JsonElement authored, SymbolTarget target)
    {
        if (authored.TryGetProperty(LabelKey, out var label) && label.ValueKind == JsonValueKind.String)
        {
            target.Owner[target.LabelProperty] = label.GetString();
        }

        if (authored.TryGetProperty(MarkerStyleKey, out var markerStyle)
            && markerStyle.ValueKind == JsonValueKind.String
            && target.Symbol is JsonObject symbolObject
            && StringOf(symbolObject["type"]) == MarkerSymbolType)
        {
            symbolObject["style"] = markerStyle.GetString();
        }
    }

    private static string? ClassInfosProperty(string? rendererType) => rendererType switch
    {
        "uniqueValue" => "uniqueValueInfos",
        "classBreaks" => "classBreakInfos",
        _ => null
    };

    private static string? ClassKey(JsonElement info, string rendererType)
    {
        if (info.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (rendererType == "uniqueValue")
        {
            return info.TryGetProperty("value", out var value)
                ? GeoServicesToMapLibreConverter.ConvertValueTokenAsString(value)
                : null;
        }

        return info.TryGetProperty("classMaxValue", out var maxValue) && StyleParsingHelpers.TryGetDouble(maxValue, out var max)
            ? ClassBreakKey(max)
            : null;
    }

    private static string? ClassKey(JsonObject info, string? rendererType)
    {
        if (rendererType is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(info.ToJsonString());
        return ClassKey(document.RootElement, rendererType);
    }

    private static string? StringOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string ClassBreakKey(double classMaxValue)
        => classMaxValue.ToString("R", CultureInfo.InvariantCulture);

    private static (JsonElement Renderer, string Type)? RendererOf(JsonElement drawingInfo)
        => drawingInfo.ValueKind == JsonValueKind.Object
            && drawingInfo.TryGetProperty("renderer", out var renderer)
            && renderer.ValueKind == JsonValueKind.Object
            && renderer.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
                ? (renderer, type.GetString() ?? string.Empty)
                : null;
}
