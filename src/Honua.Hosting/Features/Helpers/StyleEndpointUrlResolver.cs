// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Configuration;
using Honua.Infrastructure.SharedCaching;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Helpers;

// TileJSON requires absolute tile endpoints, and the canonical and deprecated style routes must emit the same document.
// Sources served only by the owned /tiles route advertise a zoom range no wider than that route accepts:
// MapLibre requests every level up to a source's maxzoom rather than overzooming the last served one.
internal sealed record StyleUrlContext(string BaseUrl, HttpRequest? Request, TileLimits TileLimits)
{
    public static StyleUrlContext From(HttpContext context) => new(
        BaseUrlResolver.GetBaseUrl(context),
        context.Request,
        context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles);

    // The style's own layer, whose tile templates carry its current generation.
    public LayerTileGeneration? OwnedLayerGeneration { get; init; }

    // When the style's layer cannot be addressed by its storage number (for example a second
    // filtered layer of a dataset), rewrite that layer's tile template to this route.
    public OwnedLayerTileTemplate? OwnedLayerTile { get; init; }
}

internal readonly record struct LayerTileGeneration(int LayerId, string Generation);

internal readonly record struct OwnedLayerTileTemplate(int LayerId, string Template);

internal static class StyleEndpointUrlResolver
{
    public static JsonElement Resolve(JsonElement style, StyleUrlContext urlContext)
    {
        if (style.ValueKind != JsonValueKind.Object)
        {
            return style;
        }

        var resolved = Resolve(style.GetRawText(), urlContext, out var changed);
        if (!changed)
        {
            return style;
        }

        using var document = JsonDocument.Parse(resolved);
        return document.RootElement.Clone();
    }

    public static string Resolve(string styleJson, StyleUrlContext urlContext)
        => Resolve(styleJson, urlContext, out _);

    private static string Resolve(string styleJson, StyleUrlContext urlContext, out bool changed)
    {
        var (baseUrl, _, tileLimits) = urlContext;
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

        var assetContext = urlContext with { Request = null, OwnedLayerGeneration = null, OwnedLayerTile = null };
        changed = StyleGlyphs.EnsureReferenced(root);
        changed |= ResolveProperty(root, "sprite", assetContext);
        changed |= ResolveProperty(root, "glyphs", assetContext);

        if (root["sources"] is JsonObject sources)
        {
            var tileJsonContext = urlContext with { OwnedLayerTile = null };
            foreach (var source in sources)
            {
                if (source.Value is not JsonObject sourceObject)
                {
                    continue;
                }

                changed |= ResolveProperty(sourceObject, "url", tileJsonContext);
                if (sourceObject["tiles"] is not JsonArray tiles)
                {
                    continue;
                }

                for (var index = 0; index < tiles.Count; index++)
                {
                    if (tiles[index] is JsonValue value && value.TryGetValue<string>(out var url))
                    {
                        var resolvedUrl = ResolveUrl(url, urlContext);
                        if (!string.Equals(url, resolvedUrl, StringComparison.Ordinal))
                        {
                            tiles[index] = resolvedUrl;
                            changed = true;
                        }
                    }
                }

                if (IsServedOnlyByOwnedVectorTiles(tiles, baseUrl))
                {
                    changed |= StyleSourceZoomRange.Narrow(sourceObject, tileLimits);
                }
            }
        }

        return changed ? root.ToJsonString() : styleJson;
    }

    private static bool ResolveProperty(JsonObject root, string propertyName, StyleUrlContext urlContext)
    {
        if (root[propertyName] is JsonValue value && value.TryGetValue<string>(out var url))
        {
            var resolved = ResolveUrl(url, urlContext);
            if (!string.Equals(url, resolved, StringComparison.Ordinal))
            {
                root[propertyName] = resolved;
                return true;
            }
        }

        return false;
    }

    // Root-relative only: "//host/..." is scheme-relative and already names an origin.
    private static string ResolveUrl(string url, StyleUrlContext urlContext)
    {
        var (baseUrl, request, _) = urlContext;
        var resolved = url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
            ? string.Concat(baseUrl.TrimEnd('/'), url)
            : url;
        if (!IsOwnedTileUrl(resolved, baseUrl))
        {
            return resolved;
        }

        // Only our known tile/TileJSON routes inherit a URL token. A stored style can
        // reference external sources, redirects, sprites or glyphs; never disclose the
        // caller's credential to those URLs, or overwrite a source's own credential.
        var query = QueryOf(resolved);
        var rewritten = urlContext.OwnedLayerTile is { } ownedTile
            && IsLayerTileTemplate(resolved, baseUrl, ownedTile.LayerId)
            ? ReplaceLayerTileTemplate(resolved, baseUrl, ownedTile.Template)
            : resolved;
        if (request is not null && !query.ContainsKey("token"))
        {
            rewritten = BaseUrlResolver.PreserveToken(request, rewritten);
        }

        return urlContext.OwnedLayerGeneration is { } owned
            && !query.ContainsKey(TileGeneration.QueryParameter)
            && IsLayerTileTemplate(rewritten, baseUrl, owned.LayerId)
            ? TileGeneration.Address(rewritten, owned.Generation)
            : rewritten;
    }

    private static string ReplaceLayerTileTemplate(string resolved, string baseUrl, string template)
    {
        var queryIndex = resolved.IndexOf('?');
        var target = string.Concat(baseUrl.TrimEnd('/'), template);
        if (queryIndex < 0 || queryIndex == resolved.Length - 1)
        {
            return target;
        }

        var existingQuery = resolved[(queryIndex + 1)..];
        return string.Concat(target, target.Contains('?', StringComparison.Ordinal) ? '&' : '?', existingQuery);
    }

    private static Dictionary<string, Microsoft.Extensions.Primitives.StringValues> QueryOf(string url)
    {
        var queryIndex = url.IndexOf('?');
        return queryIndex >= 0 ? QueryHelpers.ParseQuery(url[queryIndex..]) : [];
    }

    private static bool IsLayerTileTemplate(string url, string baseUrl, int layerId)
        => url.Split('?')[0].Equals(
            string.Concat(baseUrl.TrimEnd('/'), "/tiles/", layerId.ToString(CultureInfo.InvariantCulture), "/{z}/{x}/{y}.mvt"),
            StringComparison.Ordinal);

    private static bool IsServedOnlyByOwnedVectorTiles(JsonArray tiles, string baseUrl)
    {
        if (tiles.Count == 0)
        {
            return false;
        }

        foreach (var tile in tiles)
        {
            if (tile is not JsonValue value || !value.TryGetValue<string>(out var url) ||
                !IsOwnedVectorTileTemplate(url, baseUrl))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOwnedVectorTileTemplate(string url, string baseUrl)
        => (IsOwnedNativeTileUrl(url, baseUrl) && url.Split('?')[0].EndsWith("/{z}/{x}/{y}.mvt", StringComparison.Ordinal))
            || IsOwnedOgcCollectionVectorTileUrl(url, baseUrl);

    private static bool IsOwnedTileUrl(string url, string baseUrl)
        => IsOwnedNativeTileUrl(url, baseUrl) || IsOwnedOgcCollectionVectorTileUrl(url, baseUrl);

    private static bool IsOwnedNativeTileUrl(string url, string baseUrl)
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

    private static bool IsOwnedOgcCollectionVectorTileUrl(string url, string baseUrl)
    {
        var prefix = string.Concat(baseUrl.TrimEnd('/'), "/ogc/tiles/collections/");
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.Contains('#'))
        {
            return false;
        }

        var path = url[prefix.Length..].Split('?')[0];
        var segments = path.Split('/');
        return segments.Length == 6
            && segments[0].Length > 0
            && segments[1] == "tiles"
            && string.Equals(segments[2], "WebMercatorQuad", StringComparison.Ordinal)
            && segments[3] == "{z}"
            && segments[4] == "{y}"
            && segments[5] == "{x}";
    }
}
