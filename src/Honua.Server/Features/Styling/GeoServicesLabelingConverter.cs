// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

// Converts GeoServices drawingInfo.labelingInfo classes into MapLibre symbol layers.
internal static partial class GeoServicesLabelingConverter
{
    private const double MinZoom = 0d;
    private const double MaxZoom = 24d;
    private const double OffsetEpsilon = 0.001d;
    private const double DefaultTextSizePx = 16d;

    public static string AppendLabelLayers(
        string mapLibreStyleJson,
        JsonElement drawingInfo,
        LabelingConversionContext context)
    {
        if (drawingInfo.ValueKind != JsonValueKind.Object
            || !drawingInfo.TryGetProperty("labelingInfo", out var labelingInfo)
            || labelingInfo.ValueKind != JsonValueKind.Array
            || labelingInfo.GetArrayLength() == 0)
        {
            return mapLibreStyleJson;
        }

        var labelLayers = BuildLabelLayers(labelingInfo, context);
        if (labelLayers.Count == 0
            || JsonNode.Parse(mapLibreStyleJson) is not JsonObject style
            || style["layers"] is not JsonArray existingLayers)
        {
            return mapLibreStyleJson;
        }

        foreach (var labelLayer in labelLayers)
        {
            var node = JsonSerializer.SerializeToNode(labelLayer, StyleJsonContext.Default.DictionaryStringObject);
            if (node is not null)
            {
                existingLayers.Add(node);
            }
        }

        return style.ToJsonString();
    }

    private static List<Dictionary<string, object?>> BuildLabelLayers(
        JsonElement labelingInfo,
        LabelingConversionContext context)
    {
        var results = new List<Dictionary<string, object?>>();
        var index = 0;

        foreach (var labelClass in labelingInfo.EnumerateArray())
        {
            if (labelClass.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (TryBuildLabelLayer(labelClass, context, index) is { } layer)
            {
                results.Add(layer);
                index++;
            }
        }

        return results;
    }

    private static Dictionary<string, object?>? TryBuildLabelLayer(
        JsonElement labelClass,
        LabelingConversionContext context,
        int index)
    {
        var textField = ExtractTextField(labelClass);
        if (textField is null)
        {
            context.Unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.SymbolTypeUnsupported,
                SymbolizerType = "labelingInfo",
                Guidance = "Label expression could not be converted to a MapLibre text-field expression; only simple field references ($feature.field or [field]) or string literals are supported."
            });
            return null;
        }

        WarnOnWhereClause(labelClass, context.Unsupported);
        var layout = new Dictionary<string, object?> { ["text-field"] = textField };
        var paint = new Dictionary<string, object?>();
        ApplyPlacement(labelClass, layout);

        if (labelClass.TryGetProperty("symbol", out var symbol) && symbol.ValueKind == JsonValueKind.Object)
        {
            ApplyTextSymbol(symbol, layout, paint);
        }

        var layer = BuildLabelLayerDocument(context.Layer, index, new LabelLayerStyle(layout, paint));
        ApplyScaleZoomBounds(labelClass, layer);
        return layer;
    }

    private static Dictionary<string, object?> BuildLabelLayerDocument(
        StyleLayerDescriptor layerDescriptor,
        int index,
        LabelLayerStyle style)
    {
        var layer = new Dictionary<string, object?>
        {
            ["id"] = index == 0 ? $"layer-{layerDescriptor.Id}-label" : $"layer-{layerDescriptor.Id}-label-{index}",
            ["type"] = "symbol",
            ["source"] = StyleDefaults.GetSourceId(layerDescriptor),
            ["source-layer"] = StyleDefaults.SourceLayerName,
            ["layout"] = style.Layout
        };

        if (style.Paint.Count > 0)
        {
            layer["paint"] = style.Paint;
        }

        return layer;
    }

    private static void WarnOnWhereClause(JsonElement labelClass, List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (labelClass.TryGetProperty("where", out var whereElement)
            && whereElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(whereElement.GetString()))
        {
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.SymbolTypeUnsupported,
                SymbolizerType = "labelingInfo",
                Guidance = "Label class 'where' SQL filter is not converted to a MapLibre filter; all features in the layer receive this label."
            });
        }
    }

    private static object? ExtractTextField(JsonElement labelClass)
    {
        string? raw = null;
        if (labelClass.TryGetProperty("labelExpressionInfo", out var exprInfo)
            && exprInfo.ValueKind == JsonValueKind.Object
            && exprInfo.TryGetProperty("expression", out var arcadeExpr)
            && arcadeExpr.ValueKind == JsonValueKind.String)
        {
            raw = arcadeExpr.GetString();
        }
        else if (labelClass.TryGetProperty("labelExpression", out var legacyExpr)
            && legacyExpr.ValueKind == JsonValueKind.String)
        {
            raw = legacyExpr.GetString();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (MatchFieldName(trimmed) is { } fieldName)
        {
            return new object?[] { "get", fieldName };
        }

        return MatchQuotedLiteral(trimmed);
    }

    private static string? MatchFieldName(string expression)
    {
        var match = ArcadeDotFieldRegex().Match(expression);
        if (!match.Success)
        {
            match = ArcadeBracketFieldRegex().Match(expression);
        }

        if (!match.Success)
        {
            match = LegacyBracketFieldRegex().Match(expression);
        }

        if (!match.Success)
        {
            return null;
        }

        var fieldName = match.Groups["field"].Value;
        return string.IsNullOrWhiteSpace(fieldName) ? null : fieldName;
    }

    private static string? MatchQuotedLiteral(string expression)
    {
        if (expression.Length < 2)
        {
            return null;
        }

        var quote = expression[0];
        if ((quote != '"' && quote != '\'') || expression[^1] != quote)
        {
            return null;
        }

        var inner = expression[1..^1];
        if (string.IsNullOrWhiteSpace(inner) || inner.Contains(quote, StringComparison.Ordinal))
        {
            return null;
        }

        return inner;
    }

    private static void ApplyTextSymbol(
        JsonElement symbol,
        Dictionary<string, object?> layout,
        Dictionary<string, object?> paint)
    {
        if (symbol.TryGetProperty("color", out var colorElement)
            && StyleJsonUtilities.TryParseGeoServicesColor(colorElement, out var color))
        {
            paint["text-color"] = color.ToRgbaString();
        }

        if (symbol.TryGetProperty("haloColor", out var haloElement)
            && StyleJsonUtilities.TryParseGeoServicesColor(haloElement, out var haloColor))
        {
            paint["text-halo-color"] = haloColor.ToRgbaString();
        }

        if (TryGetPositiveNumber(symbol, "haloSize") is { } haloSizePt)
        {
            paint["text-halo-width"] = StyleUnitConversions.PointsToPixels(haloSizePt);
        }

        ApplyFont(symbol, layout);
        ApplyOffsetsAndAngle(symbol, layout);
    }

    private static void ApplyFont(JsonElement symbol, Dictionary<string, object?> layout)
    {
        if (!symbol.TryGetProperty("font", out var font) || font.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (font.TryGetProperty("family", out var familyElement)
            && familyElement.ValueKind == JsonValueKind.String
            && familyElement.GetString() is { Length: > 0 } family)
        {
            layout["text-font"] = new[] { family };
        }

        if (TryGetPositiveNumber(font, "size") is { } sizePt)
        {
            layout["text-size"] = StyleUnitConversions.PointsToPixels(sizePt);
        }
    }

    private static void ApplyOffsetsAndAngle(JsonElement symbol, Dictionary<string, object?> layout)
    {
        var xOffset = TryGetFiniteNumber(symbol, "xoffset") ?? 0d;
        var yOffset = TryGetFiniteNumber(symbol, "yoffset") ?? 0d;
        if (Math.Abs(xOffset) > OffsetEpsilon || Math.Abs(yOffset) > OffsetEpsilon)
        {
            var textSizePx = layout.TryGetValue("text-size", out var sizeObj) && sizeObj is double size && size > 0d
                ? size
                : DefaultTextSizePx;
            var xOffsetEm = StyleUnitConversions.PointsToPixels(xOffset) / textSizePx;
            var yOffsetEm = -StyleUnitConversions.PointsToPixels(yOffset) / textSizePx;
            layout["text-offset"] = new[]
            {
                Math.Round(xOffsetEm, 4, MidpointRounding.AwayFromZero),
                Math.Round(yOffsetEm, 4, MidpointRounding.AwayFromZero)
            };
        }

        if (TryGetFiniteNumber(symbol, "angle") is { } angle && Math.Abs(angle) > OffsetEpsilon)
        {
            layout["text-rotate"] = angle;
        }
    }

    private static void ApplyPlacement(JsonElement labelClass, Dictionary<string, object?> layout)
    {
        if (!labelClass.TryGetProperty("labelPlacement", out var placementElement)
            || placementElement.ValueKind != JsonValueKind.String
            || placementElement.GetString() is not { Length: > 0 } placement)
        {
            return;
        }

        if (placement.StartsWith("esriServerLinePlacement", StringComparison.OrdinalIgnoreCase))
        {
            layout["symbol-placement"] = "line";
            return;
        }

        var anchor = placement switch
        {
            "esriServerPointLabelPlacementAboveCenter" => "bottom",
            "esriServerPointLabelPlacementBelowCenter" => "top",
            "esriServerPointLabelPlacementCenterLeft" => "right",
            "esriServerPointLabelPlacementCenterRight" => "left",
            "esriServerPointLabelPlacementCenterCenter" => "center",
            "esriServerPointLabelPlacementAboveRight" => "bottom-left",
            "esriServerPointLabelPlacementAboveLeft" => "bottom-right",
            "esriServerPointLabelPlacementBelowRight" => "top-left",
            "esriServerPointLabelPlacementBelowLeft" => "top-right",
            _ => null
        };

        if (anchor is not null)
        {
            layout["text-anchor"] = anchor;
        }
    }

    private static void ApplyScaleZoomBounds(JsonElement labelClass, Dictionary<string, object?> layer)
    {
        if (TryGetPositiveNumber(labelClass, "minScale") is { } minScale
            && ScaleToZoom(minScale) is { } minZoom and > MinZoom)
        {
            layer["minzoom"] = minZoom;
        }

        if (TryGetPositiveNumber(labelClass, "maxScale") is { } maxScale
            && ScaleToZoom(maxScale) is { } maxZoom)
        {
            layer["maxzoom"] = maxZoom;
        }
    }

    private static double? ScaleToZoom(double scaleDenominator)
        => RenderZoom.FromScaleDenominator(scaleDenominator).Level is { } zoom
            ? Math.Round(Math.Clamp(zoom, MinZoom, MaxZoom), 2, MidpointRounding.AwayFromZero)
            : null;

    private static double? TryGetFiniteNumber(JsonElement element, string property)
        => element.TryGetProperty(property, out var prop)
            && StyleParsingHelpers.TryGetDouble(prop, out var value)
            && double.IsFinite(value)
                ? value
                : null;

    private static double? TryGetPositiveNumber(JsonElement element, string property)
        => TryGetFiniteNumber(element, property) is { } value and > 0d ? value : null;

    [GeneratedRegex(@"^\$feature\.(?<field>[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ArcadeDotFieldRegex();

    [GeneratedRegex(@"^\$feature\[(?:'(?<field>[^']+)'|""(?<field>[^""]+)"")\]$", RegexOptions.CultureInvariant)]
    private static partial Regex ArcadeBracketFieldRegex();

    [GeneratedRegex(@"^\[(?<field>[^\[\]]+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyBracketFieldRegex();

    private readonly record struct LabelLayerStyle(
        Dictionary<string, object?> Layout,
        Dictionary<string, object?> Paint);
}

internal readonly record struct LabelingConversionContext(
    StyleLayerDescriptor Layer,
    List<UnsupportedSymbolizerInfo> Unsupported);
