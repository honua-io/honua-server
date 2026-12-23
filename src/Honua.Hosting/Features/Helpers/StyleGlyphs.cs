// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Infrastructure.Helpers;

// MapLibre refuses a whole style when a layer has text-field and the document names no glyphs.
internal static class StyleGlyphs
{
    // Both the route and the style's "glyphs" template, which share the {fontstack} and {range} placeholders.
    internal const string UrlTemplate = "/api/styles/glyphs/{fontstack}/{range}.pbf";

    public static string EnsureReferenced(string styleJson)
    {
        try
        {
            return JsonNode.Parse(styleJson) is JsonObject style && EnsureReferenced(style)
                ? style.ToJsonString()
                : styleJson;
        }
        catch (JsonException)
        {
            return styleJson;
        }
    }

    public static bool EnsureReferenced(JsonObject style)
    {
        if (NamesGlyphs(style) || !HasTextField(style))
        {
            return false;
        }

        style["glyphs"] = UrlTemplate;
        return true;
    }

    private static bool NamesGlyphs(JsonObject style)
        => style["glyphs"] is JsonValue value && value.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url);

    private static bool HasTextField(JsonObject style)
        => style["layers"] is JsonArray layers
           && layers.Any(layer => layer is JsonObject styleLayer
               && styleLayer["layout"] is JsonObject layout
               && layout.ContainsKey("text-field"));
}
