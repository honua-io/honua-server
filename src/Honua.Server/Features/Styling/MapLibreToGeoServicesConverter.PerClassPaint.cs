// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Styling.Domain;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreToGeoServicesConverter
{
    private sealed record PerClassLookup<T> where T : struct
    {
        public Dictionary<string, T> ByMatchKey { get; init; } = new(StringComparer.Ordinal);

        public List<T> ByBreakIndex { get; init; } = [];

        public T? Fallback { get; init; }
    }

    private sealed record PerClassPaintOverrides
    {
        public PerClassLookup<double>? SizePoints { get; init; }

        public PerClassLookup<double>? LineWidthPoints { get; init; }

        public PerClassLookup<StyleColor>? OutlineColor { get; init; }

        public PerClassLookup<double>? OutlineWidthPoints { get; init; }
    }

    private sealed record PerClassExtractionInput
    {
        public required JsonElement Paint { get; init; }

        public JsonElement? OutlineLayer { get; init; }

        public required GeometryType GeometryType { get; init; }

        public required string Field { get; init; }

        public required string Mode { get; init; }
    }

    private sealed record OverrideValues
    {
        public double? SizePoints { get; init; }

        public double? LineWidthPoints { get; init; }

        public StyleColor? OutlineColor { get; init; }

        public double? OutlineWidthPoints { get; init; }
    }

    private sealed record DrawingInfoBuildTarget
    {
        public required FoldedLayer FoldedLayer { get; init; }

        public JsonElement? OutlineLayer { get; init; }

        public required StyleLayerDescriptor Layer { get; init; }

        public JsonElement? Metadata { get; init; }
    }

    private readonly record struct UnwrappedCase(JsonElement Expression, JsonElement? Fallback);

    private readonly record struct PropertyExtractTarget(string Property, string Field, string Mode);

    private static string FinalizePerClassDrawingInfo(
        Dictionary<string, object?> drawingInfo,
        PerClassExtractionInput input,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        var overrides = ExtractPerClassOverrides(input, downgrades);
        if (input.Mode == "match")
        {
            ApplyPerClassOverridesToUniqueValues(drawingInfo, input.GeometryType, overrides);
        }
        else
        {
            ApplyPerClassOverridesToClassBreaks(drawingInfo, input.GeometryType, overrides);
        }

        return StyleJsonUtilities.Serialize(drawingInfo);
    }

    private static PerClassPaintOverrides ExtractPerClassOverrides(
        PerClassExtractionInput input,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        return input.GeometryType switch
        {
            GeometryType.Point or GeometryType.MultiPoint => ExtractPointOverrides(input, downgrades),
            GeometryType.LineString or GeometryType.MultiLineString => ExtractLineOverrides(input, downgrades),
            GeometryType.Polygon or GeometryType.MultiPolygon or GeometryType.GeometryCollection =>
                ExtractPolygonOverrides(input, downgrades),
            _ => new PerClassPaintOverrides()
        };
    }

    private static PerClassPaintOverrides ExtractPointOverrides(
        PerClassExtractionInput input,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        var sizePx = ExtractNumericProperty(input.Paint, new PropertyExtractTarget("circle-radius", input.Field, input.Mode), downgrades);
        var strokeColor = ExtractColorProperty(input.Paint, new PropertyExtractTarget("circle-stroke-color", input.Field, input.Mode), downgrades);
        var strokeWidth = ExtractNumericProperty(input.Paint, new PropertyExtractTarget("circle-stroke-width", input.Field, input.Mode), downgrades);

        return new PerClassPaintOverrides
        {
            SizePoints = TransformLookup(sizePx, radiusPx => StyleUnitConversions.PixelsToPoints(radiusPx * 2d)),
            OutlineColor = strokeColor,
            OutlineWidthPoints = TransformLookup(strokeWidth, StyleUnitConversions.PixelsToPoints)
        };
    }

    private static PerClassPaintOverrides ExtractLineOverrides(
        PerClassExtractionInput input,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        var widthPx = ExtractNumericProperty(input.Paint, new PropertyExtractTarget("line-width", input.Field, input.Mode), downgrades);
        return new PerClassPaintOverrides
        {
            LineWidthPoints = TransformLookup(widthPx, StyleUnitConversions.PixelsToPoints)
        };
    }

    private static PerClassPaintOverrides ExtractPolygonOverrides(
        PerClassExtractionInput input,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        if (!input.OutlineLayer.HasValue || !TryGetPaintProperty(input.OutlineLayer.Value, out var outlinePaint))
        {
            return new PerClassPaintOverrides();
        }

        var outlineColor = ExtractColorProperty(outlinePaint, new PropertyExtractTarget("line-color", input.Field, input.Mode), downgrades);
        var outlineWidth = ExtractNumericProperty(outlinePaint, new PropertyExtractTarget("line-width", input.Field, input.Mode), downgrades);

        return new PerClassPaintOverrides
        {
            OutlineColor = outlineColor,
            OutlineWidthPoints = TransformLookup(outlineWidth, StyleUnitConversions.PixelsToPoints)
        };
    }

    private static void ApplyPerClassOverridesToUniqueValues(
        Dictionary<string, object?> drawingInfo,
        GeometryType geometryType,
        PerClassPaintOverrides overrides)
    {
        if (drawingInfo["renderer"] is not Dictionary<string, object?> renderer
            || renderer["uniqueValueInfos"] is not List<Dictionary<string, object?>> infos)
        {
            return;
        }

        foreach (var info in infos)
        {
            if (info["symbol"] is not Dictionary<string, object?> symbol)
            {
                continue;
            }

            var key = FormatObjectKey(info["value"]);
            ApplyStopOverride(symbol, geometryType, new OverrideValues
            {
                SizePoints = LookupMatch(overrides.SizePoints, key),
                LineWidthPoints = LookupMatch(overrides.LineWidthPoints, key),
                OutlineColor = LookupMatch(overrides.OutlineColor, key),
                OutlineWidthPoints = LookupMatch(overrides.OutlineWidthPoints, key)
            });
        }

        ApplyDefaultIfPresent(renderer, geometryType, overrides);
    }

    private static void ApplyPerClassOverridesToClassBreaks(
        Dictionary<string, object?> drawingInfo,
        GeometryType geometryType,
        PerClassPaintOverrides overrides)
    {
        if (drawingInfo["renderer"] is not Dictionary<string, object?> renderer
            || renderer["classBreakInfos"] is not List<Dictionary<string, object?>> infos)
        {
            return;
        }

        for (var i = 0; i < infos.Count; i++)
        {
            if (infos[i]["symbol"] is not Dictionary<string, object?> symbol)
            {
                continue;
            }

            ApplyStopOverride(symbol, geometryType, new OverrideValues
            {
                SizePoints = LookupIndex(overrides.SizePoints, i),
                LineWidthPoints = LookupIndex(overrides.LineWidthPoints, i),
                OutlineColor = LookupIndex(overrides.OutlineColor, i),
                OutlineWidthPoints = LookupIndex(overrides.OutlineWidthPoints, i)
            });
        }

        ApplyDefaultIfPresent(renderer, geometryType, overrides);
    }

    private static void ApplyDefaultIfPresent(
        Dictionary<string, object?> renderer,
        GeometryType geometryType,
        PerClassPaintOverrides overrides)
    {
        if (renderer.TryGetValue("defaultSymbol", out var defaultObj)
            && defaultObj is Dictionary<string, object?> defaultSymbol)
        {
            ApplyStopOverride(defaultSymbol, geometryType, new OverrideValues
            {
                SizePoints = overrides.SizePoints?.Fallback,
                LineWidthPoints = overrides.LineWidthPoints?.Fallback,
                OutlineColor = overrides.OutlineColor?.Fallback,
                OutlineWidthPoints = overrides.OutlineWidthPoints?.Fallback
            });
        }
    }

    private static void ApplyStopOverride(
        Dictionary<string, object?> symbol,
        GeometryType geometryType,
        OverrideValues values)
    {
        if (geometryType is GeometryType.Point or GeometryType.MultiPoint && values.SizePoints.HasValue)
        {
            symbol["size"] = values.SizePoints.Value;
        }

        if (geometryType is GeometryType.LineString or GeometryType.MultiLineString && values.LineWidthPoints.HasValue)
        {
            symbol["width"] = values.LineWidthPoints.Value;
        }

        if (values.OutlineColor.HasValue || values.OutlineWidthPoints.HasValue)
        {
            ApplyOutlineOverride(symbol, values.OutlineColor, values.OutlineWidthPoints);
        }
    }

    private static void ApplyOutlineOverride(
        Dictionary<string, object?> symbol,
        StyleColor? outlineColor,
        double? outlineWidthPoints)
    {
        if (outlineColor is { A: 0 } && (outlineWidthPoints is null or <= 0d))
        {
            symbol["outline"] = null;
            return;
        }

        var existingOutline = symbol.TryGetValue("outline", out var obj) ? obj as Dictionary<string, object?> : null;
        if (existingOutline is null)
        {
            var color = outlineColor ?? new StyleColor(0, 0, 0, 255);
            var width = outlineWidthPoints ?? StyleDefaults.DefaultOutlineWidthPoints;
            symbol["outline"] = GeoServicesStyleBuilder.BuildOutlineSymbol(color, width);
            return;
        }

        if (outlineColor.HasValue)
        {
            existingOutline["color"] = outlineColor.Value.ToArray();
        }

        if (outlineWidthPoints.HasValue)
        {
            existingOutline["width"] = outlineWidthPoints.Value;
        }
    }
}
