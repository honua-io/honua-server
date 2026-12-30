// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static partial class StyleTranslator
{
    public static MapLibreStyleLayer[] ParseStyleLayers(string? mapLibreStyleJson, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(mapLibreStyleJson))
        {
            return [];
        }

        var trimmed = mapLibreStyleJson.TrimStart();
        if (trimmed.Length == 0)
        {
            return [];
        }

        try
        {
            if (trimmed[0] == '[')
            {
                return JsonSerializer.Deserialize(mapLibreStyleJson, MapLibreStyleJsonContext.Default.MapLibreStyleLayerArray) ?? [];
            }

            if (trimmed[0] == '{')
            {
                var document = JsonSerializer.Deserialize(mapLibreStyleJson, MapLibreStyleJsonContext.Default.MapLibreStyleDocument);
                if (document?.Layers is { Length: > 0 })
                {
                    return document.Layers;
                }

                var layer = JsonSerializer.Deserialize(mapLibreStyleJson, MapLibreStyleJsonContext.Default.MapLibreStyleLayer);
                return layer != null ? [layer] : [];
            }
        }
        catch (JsonException exception)
        {
            LogParseFailure(logger, exception);
            return [];
        }

        return [];
    }

    private static void LogParseFailure(ILogger? logger, JsonException exception)
    {
        if (logger is not null)
        {
            RasterMapRenderingPipelineLog.StyleJsonParseFailed(logger, exception);
        }
    }

    public static string[] CollectReferencedFields(MapLibreStyleLayer[] styleLayers)
    {
        if (styleLayers.Length == 0)
        {
            return [];
        }

        var fields = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var styleLayer in styleLayers)
        {
            CollectReferencedFields(styleLayer.Filter, fields, seen);
            CollectReferencedFields(styleLayer.Paint, fields, seen);
            CollectReferencedFields(styleLayer.Layout, fields, seen);
        }

        return fields.Count == 0 ? [] : [.. fields];
    }

    // The zoom walk prefers a false positive, because a false negative caches a value frozen at the first zoom.
    public static bool UsesZoomExpression(MapLibreStyleLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);

        return ContainsZoomExpression(layer.Filter) ||
               ContainsZoomExpression(layer.Paint) ||
               ContainsZoomExpression(layer.Layout);
    }

    private static bool ContainsZoomExpression(Dictionary<string, MapLibreExpression>? expressions)
    {
        if (expressions == null || expressions.Count == 0)
        {
            return false;
        }

        return expressions.Values.Any(expression => ContainsZoomExpression(expression));
    }

    private static bool ContainsZoomExpression(MapLibreExpression? expression)
    {
        if (!expression.HasValue ||
            expression.Value.Kind != MapLibreExpressionKind.Array ||
            expression.Value.Items is not { Length: > 0 } items)
        {
            return false;
        }

        if (TryGetString(items[0], out var op) &&
            string.Equals(op, "zoom", StringComparison.Ordinal))
        {
            return true;
        }

        return items.Any(item => ContainsZoomExpression(item));
    }

    public static bool ShouldRenderLayer(
        MapLibreStyleLayer layer,
        RenderZoom zoom,
        ImmutableDictionary<string, object?>? properties = null)
    {
        ArgumentNullException.ThrowIfNull(zoom);

        if (zoom.Level is { } level && !IsLayerInZoomRange(layer, level))
        {
            return false;
        }

        return IsLayerVisible(layer, properties ?? ImmutableDictionary<string, object?>.Empty, zoom);
    }

    public static bool IsAnyLayerInZoomRange(MapLibreStyleLayer[] styleLayers, RenderZoom zoom)
    {
        ArgumentNullException.ThrowIfNull(styleLayers);
        ArgumentNullException.ThrowIfNull(zoom);

        if (zoom.Level is not { } level || styleLayers.Length == 0)
        {
            return true;
        }

        return styleLayers.Any(styleLayer => IsLayerInZoomRange(styleLayer, level));
    }

    public static ResolvedFillStyle ResolveFillStyle(
        MapLibreStyleLayer layer,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        ArgumentNullException.ThrowIfNull(zoom);

        var paint = layer.Paint;
        if (paint == null || paint.Count == 0)
        {
            return new ResolvedFillStyle
            {
                FillColor = new SKColor(45, 105, 165, 64),
                OutlineColor = new SKColor(45, 105, 165, 255)
            };
        }

        var fillColor = ResolveColor(paint, "fill-color", properties, zoom, new SKColor(0, 0, 0));
        var fillOpacity = ResolveFloat(paint, "fill-opacity", properties, zoom, 1f);
        var outlineColor = ResolveOptionalColor(paint, "fill-outline-color", properties, zoom);
        var antialias = ResolveBool(paint, "fill-antialias", properties, zoom, true);

        fillColor = ApplyOpacity(fillColor, fillOpacity);
        if (outlineColor.HasValue)
        {
            outlineColor = ApplyOpacity(outlineColor.Value, fillOpacity);
        }

        return new ResolvedFillStyle
        {
            FillColor = fillColor,
            OutlineColor = outlineColor,
            OutlineWidth = 1f,
            Antialias = antialias
        };
    }

    public static ResolvedLineStyle ResolveLineStyle(
        MapLibreStyleLayer layer,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        ArgumentNullException.ThrowIfNull(zoom);

        var paint = layer.Paint;
        if (paint == null || paint.Count == 0)
        {
            return new ResolvedLineStyle
            {
                LineColor = new SKColor(45, 105, 165, 255),
                LineWidth = 2f
            };
        }

        var lineColor = ResolveColor(paint, "line-color", properties, zoom, SKColors.Black);
        var lineWidth = ResolveFloat(paint, "line-width", properties, zoom, 1f);
        var lineOpacity = ResolveFloat(paint, "line-opacity", properties, zoom, 1f);

        float[]? dashArray = ResolveFloatArray(paint, "line-dasharray");

        var lineCap = SKStrokeCap.Butt;
        var lineJoin = SKStrokeJoin.Miter;

        var layout = layer.Layout;
        if (layout != null && layout.Count > 0)
        {
            var cap = ResolveString(layout, "line-cap", properties, zoom);
            if (cap != null)
            {
                lineCap = cap switch
                {
                    "round" => SKStrokeCap.Round,
                    "square" => SKStrokeCap.Square,
                    _ => SKStrokeCap.Butt
                };
            }

            var join = ResolveString(layout, "line-join", properties, zoom);
            if (join != null)
            {
                lineJoin = join switch
                {
                    "round" => SKStrokeJoin.Round,
                    "bevel" => SKStrokeJoin.Bevel,
                    _ => SKStrokeJoin.Miter
                };
            }
        }

        lineColor = ApplyOpacity(lineColor, lineOpacity);

        return new ResolvedLineStyle
        {
            LineColor = lineColor,
            LineWidth = lineWidth,
            LineOpacity = lineOpacity,
            DashArray = dashArray,
            LineCap = lineCap,
            LineJoin = lineJoin
        };
    }

    public static ResolvedCircleStyle ResolveCircleStyle(
        MapLibreStyleLayer layer,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        ArgumentNullException.ThrowIfNull(zoom);

        var paint = layer.Paint;
        if (paint == null || paint.Count == 0)
        {
            return new ResolvedCircleStyle
            {
                Radius = 5f,
                FillColor = new SKColor(45, 105, 165, 255)
            };
        }

        var radius = ResolveFloat(paint, "circle-radius", properties, zoom, 5f);
        var fillColor = ResolveColor(paint, "circle-color", properties, zoom, SKColors.Black);
        var fillOpacity = ResolveFloat(paint, "circle-opacity", properties, zoom, 1f);
        var strokeColor = ResolveOptionalColor(paint, "circle-stroke-color", properties, zoom);
        var strokeOpacity = ResolveFloat(paint, "circle-stroke-opacity", properties, zoom, 1f);
        var strokeWidth = ResolveFloat(paint, "circle-stroke-width", properties, zoom, 0f);

        fillColor = ApplyOpacity(fillColor, fillOpacity);

        if (!strokeColor.HasValue && strokeWidth > 0f)
        {
            strokeColor = SKColors.Black;
        }

        if (strokeColor.HasValue)
        {
            strokeColor = ApplyOpacity(strokeColor.Value, strokeOpacity);
        }

        return new ResolvedCircleStyle
        {
            Radius = radius,
            FillColor = fillColor,
            StrokeColor = strokeColor,
            StrokeWidth = strokeWidth
        };
    }

    public static (SKPaint fill, SKPaint? stroke) CreateDefaultPaints(
        MetadataV2GeometryType geometryType)
    {
        var strokeColor = new SKColor(45, 105, 165, 255);
        var fillColor = new SKColor(45, 105, 165, 64);

        return geometryType switch
        {
            MetadataV2GeometryType.Point or
            MetadataV2GeometryType.MultiPoint =>
                (new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = strokeColor,
                    StrokeWidth = 8f,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true
                }, null),

            MetadataV2GeometryType.LineString or
            MetadataV2GeometryType.MultiLineString =>
                (new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = strokeColor,
                    StrokeWidth = 2f,
                    IsAntialias = true,
                    StrokeCap = SKStrokeCap.Round
                }, null),

            MetadataV2GeometryType.Polygon or
            MetadataV2GeometryType.MultiPolygon =>
                (new SKPaint
                {
                    Style = SKPaintStyle.Fill,
                    Color = fillColor,
                    IsAntialias = true
                }, new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = strokeColor,
                    StrokeWidth = 1f,
                    IsAntialias = true
                }),
            _ => (new SKPaint { Style = SKPaintStyle.Fill, Color = fillColor, IsAntialias = true }, null)
        };
    }

    private static bool IsLayerVisible(
        MapLibreStyleLayer layer,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        if (layer.Layout == null || layer.Layout.Count == 0)
        {
            return true;
        }

        var visibility = ResolveString(layer.Layout, "visibility", properties, zoom);
        return !string.Equals(visibility, "none", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLayerInZoomRange(MapLibreStyleLayer layer, double zoom)
    {
        if (layer.MinZoom.HasValue && zoom < layer.MinZoom.Value)
        {
            return false;
        }

        if (layer.MaxZoom.HasValue && zoom >= layer.MaxZoom.Value)
        {
            return false;
        }

        return true;
    }

    private static SKColor ApplyOpacity(SKColor color, float opacity)
    {
        var alpha = color.Alpha * Math.Clamp(opacity, 0f, 1f);
        return color.WithAlpha((byte)Math.Clamp(alpha, 0f, 255f));
    }

    private static SKColor ResolveColor(
        Dictionary<string, MapLibreExpression> paint,
        string property,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom,
        SKColor defaultColor)
    {
        if (!TryGetExpression(paint, property, out var expression))
        {
            return defaultColor;
        }

        return expression.Kind switch
        {
            MapLibreExpressionKind.String => ExpressionEvaluator.ParseColor(expression.StringValue),
            MapLibreExpressionKind.Array => ExpressionEvaluator.EvaluateColor(expression, properties, zoom),
            _ => defaultColor
        };
    }

    private static void CollectReferencedFields(
        Dictionary<string, MapLibreExpression>? expressions,
        List<string> fields,
        HashSet<string> seen)
    {
        if (expressions == null || expressions.Count == 0)
        {
            return;
        }

        foreach (var expression in expressions.Values)
        {
            CollectReferencedFields(expression, fields, seen);
        }
    }

    private static void CollectReferencedFields(
        MapLibreExpression? expression,
        List<string> fields,
        HashSet<string> seen)
    {
        if (!expression.HasValue || expression.Value.Kind != MapLibreExpressionKind.Array || expression.Value.Items is not { Length: > 0 } items)
        {
            return;
        }

        if (TryGetString(items[0], out var op) && op != null &&
            (string.Equals(op, "get", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(op, "has", StringComparison.OrdinalIgnoreCase)) &&
            items.Length > 1 &&
            TryGetString(items[1], out var fieldName) &&
            !string.IsNullOrWhiteSpace(fieldName) &&
            seen.Add(fieldName))
        {
            fields.Add(fieldName);
        }

        foreach (var item in items)
        {
            CollectReferencedFields(item, fields, seen);
        }
    }

    private static bool TryGetString(MapLibreExpression expression, out string? value)
    {
        value = expression.Kind == MapLibreExpressionKind.String ? expression.StringValue : null;
        return value != null;
    }

    private static SKColor? ResolveOptionalColor(
        Dictionary<string, MapLibreExpression> paint,
        string property,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        if (!TryGetExpression(paint, property, out var expression))
        {
            return null;
        }

        return expression.Kind switch
        {
            MapLibreExpressionKind.String => ExpressionEvaluator.ParseColor(expression.StringValue),
            MapLibreExpressionKind.Array => ExpressionEvaluator.EvaluateColor(expression, properties, zoom),
            _ => null
        };
    }

    private static float ResolveFloat(
        Dictionary<string, MapLibreExpression> paint,
        string property,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom,
        float defaultValue)
    {
        if (!TryGetExpression(paint, property, out var expression))
        {
            return defaultValue;
        }

        return expression.Kind switch
        {
            MapLibreExpressionKind.Number => (float)expression.NumberValue,
            MapLibreExpressionKind.String => ExpressionEvaluator.ConvertToFloat(expression.StringValue, defaultValue),
            MapLibreExpressionKind.Array => ExpressionEvaluator.EvaluateFloat(expression, properties, zoom, defaultValue),
            _ => defaultValue
        };
    }

    private static bool ResolveBool(
        Dictionary<string, MapLibreExpression> paint,
        string property,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom,
        bool defaultValue)
    {
        if (!TryGetExpression(paint, property, out var expression))
        {
            return defaultValue;
        }

        return expression.Kind switch
        {
            MapLibreExpressionKind.Boolean => expression.BoolValue,
            MapLibreExpressionKind.Array => ExpressionEvaluator.Evaluate(expression, properties, zoom) is bool b ? b : defaultValue,
            _ => defaultValue
        };
    }

    private static string? ResolveString(
        Dictionary<string, MapLibreExpression> values,
        string property,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        if (!TryGetExpression(values, property, out var expression))
        {
            return null;
        }

        return expression.Kind switch
        {
            MapLibreExpressionKind.String => expression.StringValue,
            MapLibreExpressionKind.Array => ExpressionEvaluator.Evaluate(expression, properties, zoom)?.ToString(),
            _ => null
        };
    }

    private static float[]? ResolveFloatArray(
        Dictionary<string, MapLibreExpression> paint,
        string property)
    {
        if (!TryGetExpression(paint, property, out var expression))
        {
            return null;
        }

        return ExpressionEvaluator.TryGetNumberArray(expression, out var values) ? values : null;
    }

    private static bool TryGetExpression(
        Dictionary<string, MapLibreExpression> values,
        string property,
        out MapLibreExpression expression)
    {
        if (values.TryGetValue(property, out expression))
        {
            return true;
        }

        expression = default;
        return false;
    }
}
