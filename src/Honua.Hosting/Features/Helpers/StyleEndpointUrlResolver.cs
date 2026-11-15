// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Configuration;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Infrastructure.Helpers;

// TileJSON requires absolute tile endpoints, and the canonical and deprecated style routes must emit the same document.
// With tile limits, sources served only by our own /tiles route also get the zoom range that route
// accepts: stored styles carry a fixed maxzoom 22, and MapLibre requests (rather than overzooms)
// every level up to a source's maxzoom, so levels above Limits:Tiles:MaxTileZoom drew nothing.
internal static class StyleEndpointUrlResolver
{
    public static JsonElement Resolve(JsonElement style, string baseUrl, HttpRequest? request = null, TileLimits? tileLimits = null)
    {
        if (style.ValueKind != JsonValueKind.Object)
        {
            return style;
        }

        var resolved = Resolve(style.GetRawText(), baseUrl, request, tileLimits, out var changed);
        if (!changed)
        {
            return style;
        }

        using var document = JsonDocument.Parse(resolved);
        return document.RootElement.Clone();
    }

    public static string Resolve(string styleJson, string baseUrl, HttpRequest? request = null, TileLimits? tileLimits = null)
        => Resolve(styleJson, baseUrl, request, tileLimits, out _);

    private static string Resolve(string styleJson, string baseUrl, HttpRequest? request, TileLimits? tileLimits, out bool changed)
    {
        changed = false;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(styleJson);
        }
        catch (JsonException)
        {
            return styleJson;
        }

        if (node is not JsonObject root)
        {
            return styleJson;
        }

        changed = ResolveProperty(root, "sprite", baseUrl);
        changed |= ResolveProperty(root, "glyphs", baseUrl);

        if (root["sources"] is JsonObject sources)
        {
            foreach (var source in sources)
            {
                if (source.Value is not JsonObject sourceObject)
                {
                    continue;
                }

                changed |= ResolveProperty(sourceObject, "url", baseUrl, request);
                if (sourceObject["tiles"] is not JsonArray tiles)
                {
                    continue;
                }

                for (var index = 0; index < tiles.Count; index++)
                {
                    if (tiles[index] is JsonValue value && value.TryGetValue<string>(out var url))
                    {
                        var resolvedUrl = ResolveUrl(url, baseUrl, request);
                        if (!string.Equals(url, resolvedUrl, StringComparison.Ordinal))
                        {
                            tiles[index] = resolvedUrl;
                            changed = true;
                        }
                    }
                }

                if (tileLimits is not null && IsServedOnlyByOwnedVectorTiles(tiles, baseUrl))
                {
                    changed |= ClampZoomRange(sourceObject, tileLimits);
                }
            }
        }

        return changed ? root.ToJsonString() : styleJson;
    }

    private static bool ResolveProperty(JsonObject root, string propertyName, string baseUrl, HttpRequest? request = null)
    {
        if (root[propertyName] is JsonValue value && value.TryGetValue<string>(out var url))
        {
            var resolved = ResolveUrl(url, baseUrl, request);
            if (!string.Equals(url, resolved, StringComparison.Ordinal))
            {
                root[propertyName] = resolved;
                return true;
            }
        }

        return false;
    }

    // Root-relative only: "//host/..." is scheme-relative and already names an origin.
    private static string ResolveUrl(string url, string baseUrl, HttpRequest? request = null)
    {
        var resolved = url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
            ? string.Concat(baseUrl.TrimEnd('/'), url)
            : url;

        // Only our known tile/TileJSON routes inherit a URL token. A stored style can
        // reference external sources, redirects, sprites or glyphs; never disclose the
        // caller's credential to those URLs, or overwrite a source's own credential.
        if (request is null || !IsOwnedTileUrl(resolved, baseUrl))
        {
            return resolved;
        }

        var queryIndex = resolved.IndexOf('?');
        if (queryIndex >= 0 && QueryHelpers.ParseQuery(resolved[queryIndex..]).ContainsKey("token"))
        {
            return resolved;
        }

        return BaseUrlResolver.PreserveToken(request, resolved);
    }

    private static bool IsServedOnlyByOwnedVectorTiles(JsonArray tiles, string baseUrl)
    {
        if (tiles.Count == 0)
        {
            return false;
        }

        foreach (var tile in tiles)
        {
            if (tile is not JsonValue value || !value.TryGetValue<string>(out var url) ||
                !IsOwnedTileUrl(url, baseUrl) || !url.Split('?')[0].EndsWith("/{z}/{x}/{y}.mvt", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Narrow only: an author's tighter range (for example maxzoom 14 to overzoom) is kept.
    private static bool ClampZoomRange(JsonObject source, TileLimits tileLimits)
    {
        var changed = false;
        if (!TryGetZoom(source, "maxzoom", out var maxZoom) || maxZoom > tileLimits.MaxTileZoom)
        {
            source["maxzoom"] = tileLimits.MaxTileZoom;
            changed = true;
        }

        if (TryGetZoom(source, "minzoom", out var minZoom) ? minZoom < tileLimits.MinTileZoom : tileLimits.MinTileZoom > 0)
        {
            source["minzoom"] = tileLimits.MinTileZoom;
            changed = true;
        }

        return changed;
    }

    private static bool TryGetZoom(JsonObject source, string propertyName, out double zoom)
    {
        zoom = 0;
        return source[propertyName] is JsonValue value && value.TryGetValue(out zoom) && double.IsFinite(zoom);
    }

    private static bool IsOwnedTileUrl(string url, string baseUrl)
    {
        var prefix = string.Concat(baseUrl.TrimEnd('/'), "/tiles/");
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.Contains('#'))
        {
            return false;
        }

        var path = url[prefix.Length..].Split('?')[0];
        var segments = path.Split('/');
        if (!int.TryParse(segments[0], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        return (segments.Length == 2 && segments[1] == "tile.json") ||
            (segments.Length == 4 && segments[1] == "{z}" && segments[2] == "{x}" && segments[3] == "{y}.mvt");
    }
}
