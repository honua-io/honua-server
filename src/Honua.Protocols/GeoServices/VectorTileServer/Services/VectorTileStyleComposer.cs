// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Composes the GL style specification v8 document served by the GeoServices VectorTileServer
// resources/styles/root.json endpoint. Given the canonical
// MapLibre style stored for the service's primary layer (or none), it produces a
// GL v8 document whose vector source's url names this service's descriptor and whose
// tile template resolves to this service's tile/{z}/{y}/{x}.pbf route.
//
// Sprite/glyphs references are deliberately scoped: Honua serves a stub
// sprite sheet and one bundled glyph face, so emitting sprite/glyphs is useful ONLY for
// styles that actually consume them — i.e. styles with at least one `symbol` layer. When the
// composed style has a symbol layer, the composer points sprite/glyphs at THIS service's
// resources routes (absolute); otherwise it omits them. Any stale sprite/glyphs already present
// in a stored style are always replaced (when symbol layers exist) or stripped (when they don't)
// so the served document stays self-consistent.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.GeoServices.VectorTileServer.Services;

internal static class VectorTileStyleComposer
{
    internal const string DefaultSourceLayerName = "layer";

    private const string DefaultPointColor = "#2D69A5";
    private const string DefaultLineColor = "#2D69A5";
    private const string DefaultFillColor = "#2D69A5";
    private const string DefaultOutlineColor = "#1A4D80";
    private const string DefaultStrokeColor = "#FFFFFF";

    public static string Compose(VectorTileStyleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServiceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TileUrl);

        var root = TryParseStoredStyle(options.StoredMapLibreJson) ?? BuildDefaultStyle(options);

        RewriteSources(root, options);
        ApplySpriteAndGlyphs(root, options.SpriteUrl, options.GlyphsUrl);
        EnsureVersionAndName(root, options.ServiceName);

        return root.ToJsonString(SerializerOptions);
    }

    // A multi-layer service's style holds each layer's stored (or default) style layers, bound to that layer's
    // source-layer in the one vector source, in layer order; only the first background layer is kept.
    public static string ComposeLayers(VectorTileStyleOptions options, IReadOnlyList<VectorTileStyleLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServiceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TileUrl);

        var root = BuildDefaultStyle(options);
        var sources = (JsonObject)root["sources"]!;
        var styleLayers = new JsonArray();
        foreach (var layer in layers)
        {
            AppendStyleLayers(styleLayers, layer, options.SourceId);
            AppendOwnSources(sources, layer);
        }

        root["layers"] = styleLayers;
        RewriteSources(root, options);
        ApplySpriteAndGlyphs(root, options.SpriteUrl, options.GlyphsUrl);
        EnsureVersionAndName(root, options.ServiceName);

        return root.ToJsonString(SerializerOptions);
    }

    private static void AppendStyleLayers(JsonArray styleLayers, VectorTileStyleLayer layer, string sourceId)
    {
        var style = TryParseStoredStyle(layer.StoredMapLibreJson);
        var ownSources = OwnSources(style).Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        var foreignSources = ForeignSources(style).Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        var stored = style?["layers"] as JsonArray;
        var source = stored is { Count: > 0 } ? stored : BuildDefaultLayers(sourceId, layer.GeometryType);
        foreach (var styleLayer in source.OfType<JsonObject>())
        {
            var copy = (JsonObject)styleLayer.DeepClone();
            if (IsBackground(copy))
            {
                if (styleLayers.OfType<JsonObject>().Any(IsBackground))
                {
                    continue;
                }
            }
            else if (copy["source"] is JsonValue refSource && refSource.TryGetValue(out string? refName) && foreignSources.Contains(refName))
            {
                continue;
            }
            else if (copy["source"] is JsonValue own && own.TryGetValue(out string? name) && ownSources.Contains(name))
            {
                copy["source"] = OwnSourceName(layer, name);
            }
            else
            {
                copy["source"] = sourceId;
                copy["source-layer"] = layer.SourceLayer;
            }

            copy["id"] = $"{layer.SourceLayer}/{StyleLayerId(copy, styleLayers.Count)}";
            styleLayers.Add((JsonNode)copy);
        }
    }

    // Inline GeoJSON data belongs to the stored style itself; non-vector sources pointing elsewhere are dropped.
    private static IEnumerable<KeyValuePair<string, JsonNode?>> OwnSources(JsonObject? style)
        => (style?["sources"] as JsonObject ?? []).Where(entry => entry.Value is JsonObject source && IsInlineGeoJsonSource(source));

    private static IEnumerable<KeyValuePair<string, JsonNode?>> ForeignSources(JsonObject? style)
        => (style?["sources"] as JsonObject ?? []).Where(entry => entry.Value is JsonObject source && !IsVectorSource(source) && !IsInlineGeoJsonSource(source));

    private static bool IsInlineGeoJsonSource(JsonObject source)
        => source["type"] is JsonValue type
            && type.TryGetValue(out string? name)
            && string.Equals(name, "geojson", StringComparison.OrdinalIgnoreCase)
            && source["data"] is JsonObject;

    private static bool IsVectorSource(JsonObject source)
        => source["type"] is not JsonValue type || !type.TryGetValue(out string? name) || string.Equals(name, "vector", StringComparison.OrdinalIgnoreCase);

    private static void AppendOwnSources(JsonObject sources, VectorTileStyleLayer layer)
    {
        foreach (var (name, source) in OwnSources(TryParseStoredStyle(layer.StoredMapLibreJson)))
        {
            sources[OwnSourceName(layer, name)] = source!.DeepClone();
        }
    }

    private static string OwnSourceName(VectorTileStyleLayer layer, string name) => $"{layer.SourceLayer}/{name}";

    private static bool IsBackground(JsonObject styleLayer) =>
        styleLayer["type"] is JsonValue type
        && type.TryGetValue(out string? typeName)
        && string.Equals(typeName, "background", StringComparison.Ordinal);

    private static string StyleLayerId(JsonObject styleLayer, int position) =>
        styleLayer["id"] is JsonValue idValue && idValue.TryGetValue(out string? existingId)
            ? existingId
            : position.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false
    };

    private static JsonObject? TryParseStoredStyle(string? storedMapLibreJson)
    {
        if (string.IsNullOrWhiteSpace(storedMapLibreJson))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(storedMapLibreJson) as JsonObject;
        }
        catch (JsonException)
        {
            // A stored style that no longer parses should not fail the endpoint; fall back
            // to the deterministic default instead of surfacing a 500.
            return null;
        }
    }

    // Every vector source is rewritten to this service, and a stored URL that names another service is replaced or dropped.
    private static void RewriteSources(JsonObject root, VectorTileStyleOptions options)
    {
        if (root["sources"] is not JsonObject sources)
        {
            sources = new JsonObject();
            root["sources"] = sources;
        }

        RemoveForeignSources(root, sources);

        // Rewrite any existing vector source in place so layer source-bindings stay valid.
        foreach (var source in sources.ToArray().Select(entry => entry.Value).OfType<JsonObject>().Where(IsVectorSource))
        {
            RewriteVectorSource(source, options);
        }

        if (sources[options.SourceId] is not JsonObject configured)
        {
            configured = new JsonObject();
            sources[options.SourceId] = configured;
        }

        RewriteVectorSource(configured, options);
    }

    // Drop external non-vector sources and any style layers targeting them; keep inline GeoJSON.
    private static void RemoveForeignSources(JsonObject root, JsonObject sources)
    {
        var foreignSources = ForeignSources(root).Select(static entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (foreignSources.Count == 0)
        {
            return;
        }

        foreach (var foreign in foreignSources)
        {
            sources.Remove(foreign);
        }

        if (root["layers"] is not JsonArray layers)
        {
            return;
        }

        for (var i = layers.Count - 1; i >= 0; i--)
        {
            if (layers[i] is JsonObject layerObj
                && layerObj["source"] is JsonValue src
                && src.TryGetValue(out string? srcName)
                && foreignSources.Contains(srcName))
            {
                layers.RemoveAt(i);
            }
        }
    }

    private static void RewriteVectorSource(JsonObject source, VectorTileStyleOptions options)
    {
        source["type"] = "vector";
        // The url names this service's descriptor, from which clients read the fullExtent and
        // tile map; the direct tile template stays for clients that fetch tiles from
        // the style alone. A stored url never survives: it may name a service we do not serve.
        if (string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            source.Remove("url");
        }
        else
        {
            source["url"] = options.ServiceUrl;
        }

        source["tiles"] = new JsonArray(options.TileUrl);
        StyleSourceZoomRange.Narrow(source, options.TileLimits);
    }

    // Sprite and glyph references are added only when the style has a symbol layer and absolute references exist; otherwise they are stripped so the document does not advertise a resource the client would fail to fetch.
    private static void ApplySpriteAndGlyphs(JsonObject root, string? spriteUrl, string? glyphsUrl)
    {
        if (HasSymbolLayer(root)
            && !string.IsNullOrWhiteSpace(spriteUrl)
            && !string.IsNullOrWhiteSpace(glyphsUrl))
        {
            root["sprite"] = spriteUrl;
            root["glyphs"] = glyphsUrl;
            return;
        }

        root.Remove("sprite");
        root.Remove("glyphs");
    }

    private static bool HasSymbolLayer(JsonObject root)
    {
        if (root["layers"] is not JsonArray layers)
        {
            return false;
        }

        return layers.Any(layer => layer is JsonObject layerObject
            && layerObject["type"] is JsonValue typeValue
            && typeValue.TryGetValue(out string? type)
            && string.Equals(type, "symbol", StringComparison.Ordinal));
    }

    private static void EnsureVersionAndName(JsonObject root, string serviceName)
    {
        root["version"] = 8;
        if (root["name"] is null)
        {
            root["name"] = serviceName;
        }
    }

    private static JsonObject BuildDefaultStyle(VectorTileStyleOptions options)
    {
        var layers = BuildDefaultLayers(options.SourceId, options.GeometryType);

        return new JsonObject
        {
            ["version"] = 8,
            ["name"] = options.ServiceName,
            ["sources"] = new JsonObject
            {
                [options.SourceId] = new JsonObject
                {
                    ["type"] = "vector",
                    ["tiles"] = new JsonArray(options.TileUrl)
                }
            },
            ["layers"] = layers
        };
    }

    private static JsonArray BuildDefaultLayers(string sourceId, MetadataV2GeometryType geometryType)
        => geometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint
                => new JsonArray(CircleLayer(sourceId)),
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString
                => new JsonArray(LineLayer(sourceId)),
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon
                => new JsonArray(FillLayer(sourceId), FillOutlineLayer(sourceId)),
            // Unknown / mixed / non-geometric: emit a superset so any geometry renders.
            _ => new JsonArray(FillLayer(sourceId), LineLayer(sourceId), CircleLayer(sourceId)),
        };

    private static JsonObject CircleLayer(string sourceId) => new()
    {
        ["id"] = $"{sourceId}-circle",
        ["type"] = "circle",
        ["source"] = sourceId,
        ["source-layer"] = DefaultSourceLayerName,
        ["paint"] = new JsonObject
        {
            ["circle-color"] = DefaultPointColor,
            ["circle-radius"] = 4,
            ["circle-opacity"] = 0.85,
            ["circle-stroke-color"] = DefaultStrokeColor,
            ["circle-stroke-width"] = 1
        }
    };

    private static JsonObject LineLayer(string sourceId) => new()
    {
        ["id"] = $"{sourceId}-line",
        ["type"] = "line",
        ["source"] = sourceId,
        ["source-layer"] = DefaultSourceLayerName,
        ["paint"] = new JsonObject
        {
            ["line-color"] = DefaultLineColor,
            ["line-width"] = 2,
            ["line-opacity"] = 0.9
        }
    };

    private static JsonObject FillLayer(string sourceId) => new()
    {
        ["id"] = $"{sourceId}-fill",
        ["type"] = "fill",
        ["source"] = sourceId,
        ["source-layer"] = DefaultSourceLayerName,
        ["paint"] = new JsonObject
        {
            ["fill-color"] = DefaultFillColor,
            ["fill-opacity"] = 0.4
        }
    };

    private static JsonObject FillOutlineLayer(string sourceId) => new()
    {
        ["id"] = $"{sourceId}-fill-outline",
        ["type"] = "line",
        ["source"] = sourceId,
        ["source-layer"] = DefaultSourceLayerName,
        ["paint"] = new JsonObject
        {
            ["line-color"] = DefaultOutlineColor,
            ["line-width"] = 0.75,
            ["line-opacity"] = 0.8
        }
    };
}
