// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;

namespace Honua.Ai.Protocols.Mcp.MapTools;

// These property sets must track StyleTranslator fill, line, circle, and visibility handling, or Applied claims a rendering the rasterizer did not draw.
internal static class AppliedStyleRenderSupport
{
    public const string Applied = "applied";

    public const string Default = "default";

    // Constructs the rasterizer cannot draw are reported and the stored default style is not substituted for them.
    public const string UnsupportedStyleConstruct = "unsupported-style-construct";

    private static readonly Dictionary<string, HashSet<string>> HonouredPaint = new(StringComparer.Ordinal)
    {
        ["fill"] = new(StringComparer.Ordinal) { "fill-color", "fill-opacity", "fill-outline-color", "fill-antialias" },
        ["line"] = new(StringComparer.Ordinal) { "line-color", "line-width", "line-opacity", "line-dasharray" },
        ["circle"] = new(StringComparer.Ordinal)
        {
            "circle-radius", "circle-color", "circle-opacity",
            "circle-stroke-color", "circle-stroke-opacity", "circle-stroke-width",
        },
        ["symbol"] = new(StringComparer.Ordinal) { "icon-color", "icon-opacity" },
    };

    private static readonly Dictionary<string, HashSet<string>> HonouredLayout = new(StringComparer.Ordinal)
    {
        ["fill"] = new(StringComparer.Ordinal) { "visibility" },
        ["line"] = new(StringComparer.Ordinal) { "visibility", "line-cap", "line-join" },
        ["circle"] = new(StringComparer.Ordinal) { "visibility" },
        ["symbol"] = new(StringComparer.Ordinal) { "visibility", "icon-image", "icon-size", "icon-rotate" },
    };

    private static readonly string[] PointLayerTypes = ["circle", "symbol"];
    private static readonly string[] LineLayerTypes = ["line"];
    private static readonly string[] PolygonLayerTypes = ["fill", "line"];

    public static IReadOnlyList<string> FindUnsupportedConstructs(
        string? mapLibreStyleJson,
        MetadataV2GeometryType geometryType)
    {
        if (string.IsNullOrWhiteSpace(mapLibreStyleJson))
        {
            return ["the applied style has no MapLibre style document; nothing was drawn for this layer"];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(mapLibreStyleJson);
        }
        catch (JsonException)
        {
            return ["the applied style is not a valid MapLibre style document; nothing was drawn for this layer"];
        }

        using (document)
        {
            var layers = ReadStyleLayers(document.RootElement);
            if (layers.Count == 0)
            {
                return ["the applied style has no style layers; nothing was drawn for this layer"];
            }

            var drawable = DrawableLayerTypes(geometryType);
            var unsupported = new List<string>();
            foreach (var layer in layers)
            {
                var id = layer.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
                var type = layer.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
                var label = id is null ? "style layer" : $"style layer '{id}'";
                if (type is null)
                {
                    unsupported.Add($"{label} has no type");
                }
                else if (!IsRasterizableLayer(layer, type))
                {
                    unsupported.Add($"{label} type '{type}' is not rasterized by the server renderer (supported: fill, line, circle, symbol with icon-image)");
                }
                else if (drawable is not null && Array.IndexOf(drawable, type) < 0)
                {
                    unsupported.Add($"{label} type '{type}' does not draw {geometryType.ToString().ToLowerInvariant()} geometry");
                }
                else
                {
                    AddIgnoredProperties(layer, type, label, unsupported);
                }
            }

            return unsupported;
        }
    }

    private static void AddIgnoredProperties(JsonElement layer, string type, string label, List<string> unsupported)
    {
        var hasPaint = layer.TryGetProperty("paint", out var paint) && paint.ValueKind == JsonValueKind.Object;
        if (hasPaint && (string.Equals(type, "symbol", StringComparison.Ordinal) || paint.EnumerateObject().Any()))
        {
            InspectProperties(paint, HonouredPaint[type], new ExpressionScope(label, "paint", unsupported));
        }
        else if (!string.Equals(type, "symbol", StringComparison.Ordinal))
        {
            // StyleTranslator substitutes its own default symbology for a layer without paint.
            unsupported.Add($"{label} has no paint properties; the server substitutes its default symbology");
        }

        if (layer.TryGetProperty("layout", out var layout) && layout.ValueKind == JsonValueKind.Object)
        {
            InspectProperties(layout, HonouredLayout[type], new ExpressionScope(label, "layout", unsupported));
        }

        if (layer.TryGetProperty("filter", out var filter))
        {
            var context = new ExpressionWalkContext($"{label} filter", unsupported, new HashSet<string>(StringComparer.Ordinal));
            WalkExpression(filter, context);
        }
    }

    private readonly record struct ExpressionScope(string LayerLabel, string Kind, List<string> Unsupported);

    private readonly record struct ExpressionWalkContext(
        string PropertyLabel,
        List<string> Unsupported,
        HashSet<string> Reported);

    private static void InspectProperties(JsonElement properties, HashSet<string> honoured, ExpressionScope scope)
    {
        foreach (var property in properties.EnumerateObject())
        {
            if (!honoured.Contains(property.Name))
            {
                scope.Unsupported.Add($"{scope.LayerLabel} {scope.Kind} property '{property.Name}' is not rendered by the server renderer");
                continue;
            }

            var context = new ExpressionWalkContext(
                $"{scope.LayerLabel} {scope.Kind} property '{property.Name}'",
                scope.Unsupported,
                new HashSet<string>(StringComparer.Ordinal));
            if (string.Equals(property.Name, "line-dasharray", StringComparison.Ordinal))
            {
                InspectDashArrayProperty(property.Value, context);
            }
            else
            {
                WalkExpression(property.Value, context);
            }
        }
    }

    private static void InspectDashArrayProperty(JsonElement value, ExpressionWalkContext context)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
        {
            return;
        }

        var first = value[0];
        if (first.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var op = first.GetString() ?? string.Empty;
        if (!string.Equals(op, "literal", StringComparison.Ordinal) && context.Reported.Add($"op:{op}"))
        {
            context.Unsupported.Add($"{context.PropertyLabel} uses unsupported expression operator '{op}'");
        }
    }

    private static void WalkExpression(JsonElement value, ExpressionWalkContext context)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
        {
            return;
        }

        var first = value[0];
        if (first.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var op = first.GetString() ?? string.Empty;
        if (!ExpressionEvaluator.SupportedOperators.Contains(op))
        {
            if (context.Reported.Add($"op:{op}"))
            {
                context.Unsupported.Add($"{context.PropertyLabel} uses unsupported expression operator '{op}'");
            }

            WalkChildren(value, 1, context);
            return;
        }

        WalkSupportedOperands(op, value, context);
    }

    private static void WalkSupportedOperands(string op, JsonElement array, ExpressionWalkContext context)
    {
        if (string.Equals(op, "literal", StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(op, "match", StringComparison.Ordinal))
        {
            WalkMatchOperands(array, context);
            return;
        }

        if (string.Equals(op, "interpolate", StringComparison.Ordinal))
        {
            WalkInterpolateOperands(array, context);
            return;
        }

        WalkChildren(array, 1, context);
    }

    private static void WalkMatchOperands(JsonElement array, ExpressionWalkContext context)
    {
        var length = array.GetArrayLength();
        if (length > 1)
        {
            WalkExpression(array[1], context);
        }

        for (var i = 2; i < length - 1; i += 2)
        {
            WalkExpression(array[i + 1], context);
        }

        if (length >= 4)
        {
            WalkExpression(array[length - 1], context);
        }
    }

    private static void WalkInterpolateOperands(JsonElement array, ExpressionWalkContext context)
    {
        var length = array.GetArrayLength();
        if (length > 1)
        {
            CheckInterpolationCurve(array[1], context);
        }

        WalkChildren(array, 2, context);
    }

    private static void CheckInterpolationCurve(JsonElement curveElement, ExpressionWalkContext context)
    {
        if (curveElement.ValueKind != JsonValueKind.Array || curveElement.GetArrayLength() == 0)
        {
            return;
        }

        var head = curveElement[0];
        if (head.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var curve = head.GetString() ?? string.Empty;
        if (!ExpressionEvaluator.SupportedInterpolationTypes.Contains(curve) && context.Reported.Add($"curve:{curve}"))
        {
            context.Unsupported.Add($"{context.PropertyLabel} uses unsupported interpolation type '{curve}'");
        }
    }

    private static void WalkChildren(JsonElement array, int startIndex, ExpressionWalkContext context)
    {
        var length = array.GetArrayLength();
        for (var i = startIndex; i < length; i++)
        {
            WalkExpression(array[i], context);
        }
    }

    private static bool IsRasterizableLayer(JsonElement layer, string type)
        => type is "fill" or "line" or "circle"
            || (string.Equals(type, "symbol", StringComparison.Ordinal)
                && layer.TryGetProperty("layout", out var layout)
                && layout.ValueKind == JsonValueKind.Object
                && layout.TryGetProperty("icon-image", out _));

    private static string[]? DrawableLayerTypes(MetadataV2GeometryType geometryType) => geometryType switch
    {
        MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => PointLayerTypes,
        MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => LineLayerTypes,
        MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => PolygonLayerTypes,
        _ => null,
    };

    // Mirrors the renderer's StyleTranslator.ParseStyleLayers: a layer array, a style
    // document with a non-empty "layers" array, or a single style layer object.
    private static List<JsonElement> ReadStyleLayers(JsonElement root)
    {
        var layers = new List<JsonElement>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            AddObjects(root, layers);
            return layers;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return layers;
        }

        if (root.TryGetProperty("layers", out var layersElement) &&
            layersElement.ValueKind == JsonValueKind.Array &&
            layersElement.GetArrayLength() > 0)
        {
            AddObjects(layersElement, layers);
            return layers;
        }

        if (root.TryGetProperty("type", out _))
        {
            layers.Add(root);
        }

        return layers;
    }

    private static void AddObjects(JsonElement array, List<JsonElement> layers)
    {
        layers.AddRange(array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object));
    }
}
