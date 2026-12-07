// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal readonly record struct ResolvedSymbolOutline(string Color, double WidthPx, double[]? DashArray);

internal readonly record struct ResolvedClassSymbol
{
    public required string Color { get; init; }

    public double? SizePx { get; init; }

    public double? LineWidthPx { get; init; }

    public ResolvedSymbolOutline? Outline { get; init; }
}

internal readonly record struct UniqueValueClassEntry(string Key, ResolvedClassSymbol Symbol);

internal readonly record struct ClassBreakClassEntry(double? MinValue, double MaxValue, ResolvedClassSymbol Symbol);

internal sealed record UniqueValuePaintInput
{
    public required StyleLayerDescriptor Layer { get; init; }

    public required string FieldName { get; init; }

    public required IReadOnlyList<UniqueValueClassEntry> Classes { get; init; }

    public ResolvedClassSymbol? DefaultSymbol { get; init; }

    public double[]? UniformLineDashArray { get; init; }
}

internal sealed record ClassBreakPaintInput
{
    public required StyleLayerDescriptor Layer { get; init; }

    public required string FieldName { get; init; }

    public double? MinValue { get; init; }

    public required IReadOnlyList<ClassBreakClassEntry> Classes { get; init; }

    public ResolvedClassSymbol? DefaultSymbol { get; init; }

    public double[]? UniformLineDashArray { get; init; }
}

internal static class GeoServicesPerClassPaintBuilder
{
    private const double NumericEqualityEpsilon = 1e-9d;

    public static List<Dictionary<string, object?>> BuildUniqueValueLayers(
        UniqueValuePaintInput input,
        object colorExpression)
    {
        var symbols = input.Classes.Select(entry => entry.Symbol).ToList();
        var resolver = new PropertyValueResolver(
            selector => ResolveUniqueValueProperty(input, selector),
            symbols,
            input.DefaultSymbol);

        var target = new LayerPaintTarget(input.Layer, StyleDefaults.GetSourceId(input.Layer), colorExpression);
        return BuildGeometryLayers(target, new GeometryPaintPlan(resolver, input.UniformLineDashArray));
    }

    public static List<Dictionary<string, object?>> BuildClassBreakLayers(
        ClassBreakPaintInput input,
        object colorExpression)
    {
        var symbols = input.Classes.Select(entry => entry.Symbol).ToList();
        var resolver = new PropertyValueResolver(
            selector => ResolveClassBreakProperty(input, selector),
            symbols,
            input.DefaultSymbol);

        var target = new LayerPaintTarget(input.Layer, StyleDefaults.GetSourceId(input.Layer), colorExpression);
        return BuildGeometryLayers(target, new GeometryPaintPlan(resolver, input.UniformLineDashArray));
    }

    private static List<Dictionary<string, object?>> BuildGeometryLayers(
        LayerPaintTarget target,
        GeometryPaintPlan plan)
    {
        var layers = new List<Dictionary<string, object?>>();

        switch (target.Layer.GeometryType)
        {
            case GeometryType.Point:
            case GeometryType.MultiPoint:
                layers.Add(BuildPointLayer(target, plan.Resolver));
                break;
            case GeometryType.LineString:
            case GeometryType.MultiLineString:
                layers.Add(BuildLineLayer(target, plan));
                break;
            case GeometryType.Polygon:
            case GeometryType.MultiPolygon:
            case GeometryType.GeometryCollection:
                AddPolygonLayers(target, plan.Resolver, layers);
                break;
        }

        return layers;
    }

    private static Dictionary<string, object?> BuildPointLayer(
        LayerPaintTarget target,
        PropertyValueResolver resolver)
    {
        var defaultDiameterPx = StyleUnitConversions.PointsToPixels(StyleDefaults.DefaultPointSizePoints);
        var paint = new Dictionary<string, object?>
        {
            ["circle-color"] = target.ColorExpression,
            ["circle-radius"] = resolver.Resolve(new PropertySelector(
                symbol => (symbol.SizePx ?? defaultDiameterPx) / 2d,
                defaultDiameterPx / 2d))
        };

        if (resolver.HasAnyOutline)
        {
            paint["circle-stroke-color"] = resolver.Resolve(new PropertySelector(
                symbol => symbol.Outline?.Color ?? StyleDefaults.NoSymbolColor,
                StyleDefaults.NoSymbolColor));
            paint["circle-stroke-width"] = resolver.Resolve(new PropertySelector(
                symbol => symbol.Outline?.WidthPx ?? 0d,
                0d));
        }

        return BuildStyleLayer(target, new LayerTemplate("circle", "circle", paint));
    }

    private static Dictionary<string, object?> BuildLineLayer(
        LayerPaintTarget target,
        GeometryPaintPlan plan)
    {
        var paint = new Dictionary<string, object?>
        {
            ["line-color"] = target.ColorExpression,
            ["line-width"] = plan.Resolver.Resolve(new PropertySelector(
                symbol => symbol.LineWidthPx ?? StyleDefaults.DefaultLineWidth,
                StyleDefaults.DefaultLineWidth))
        };

        if (plan.UniformLineDashArray != null)
        {
            paint["line-dasharray"] = plan.UniformLineDashArray;
        }

        return BuildStyleLayer(target, new LayerTemplate("line", "line", paint));
    }

    private static void AddPolygonLayers(
        LayerPaintTarget target,
        PropertyValueResolver resolver,
        List<Dictionary<string, object?>> layers)
    {
        var fillPaint = new Dictionary<string, object?>
        {
            ["fill-color"] = target.ColorExpression
        };
        layers.Add(BuildStyleLayer(target, new LayerTemplate("fill", "fill", fillPaint)));

        if (!resolver.HasAnyOutline)
        {
            return;
        }

        var outlinePaint = new Dictionary<string, object?>
        {
            ["line-color"] = resolver.Resolve(new PropertySelector(
                symbol => symbol.Outline?.Color ?? StyleDefaults.NoSymbolColor,
                StyleDefaults.NoSymbolColor)),
            ["line-width"] = resolver.Resolve(new PropertySelector(
                symbol => symbol.Outline?.WidthPx ?? 0d,
                0d))
        };

        if (resolver.UniformOutlineDashArray is { } dashArray)
        {
            outlinePaint["line-dasharray"] = dashArray;
        }

        layers.Add(BuildStyleLayer(target, new LayerTemplate("outline", "line", outlinePaint)));
    }

    private static Dictionary<string, object?> BuildStyleLayer(
        LayerPaintTarget target,
        LayerTemplate template)
        => new()
        {
            ["id"] = $"layer-{target.Layer.Id}-{template.IdSuffix}",
            ["type"] = template.Type,
            ["source"] = target.SourceId,
            ["source-layer"] = StyleDefaults.SourceLayerName,
            ["paint"] = template.Paint
        };

    private static object ResolveUniqueValueProperty(UniqueValuePaintInput input, PropertySelector selector)
    {
        var values = input.Classes.Select(entry => selector.Extract(entry.Symbol)).ToList();
        var fallback = input.DefaultSymbol is { } defaultSymbol
            ? selector.Extract(defaultSymbol)
            : selector.UnclassifiedFallback;

        if (FindUniformValue(values, input.DefaultSymbol is not null ? fallback : null) is { } uniformValue)
        {
            return uniformValue;
        }

        var match = new List<object?> { "match", new object?[] { "to-string", new object?[] { "get", input.FieldName } } };
        for (var i = 0; i < input.Classes.Count; i++)
        {
            match.Add(input.Classes[i].Key);
            match.Add(values[i]);
        }

        match.Add(fallback);
        return new List<object?> { "case", StyleDefaults.BuildNonNullFieldGuard(input.FieldName), match, fallback };
    }

    private static object ResolveClassBreakProperty(ClassBreakPaintInput input, PropertySelector selector)
    {
        var values = input.Classes.Select(entry => selector.Extract(entry.Symbol)).ToList();
        var fallback = input.DefaultSymbol is { } defaultSymbol
            ? selector.Extract(defaultSymbol)
            : selector.UnclassifiedFallback;

        if (FindUniformValue(values, input.DefaultSymbol is not null ? fallback : null) is { } uniformValue)
        {
            return uniformValue;
        }

        var layout = new ClassBreakLayout
        {
            Field = input.FieldName,
            MinValue = input.MinValue,
            Classes = [.. input.Classes.Select((entry, index) => new ClassRange(
                index == 0 ? null : entry.MinValue,
                entry.MaxValue,
                values[index]))],
            FallbackValue = fallback
        };

        return ClassBreakExpression.Build(layout);
    }

    private static object? FindUniformValue(List<object> values, object? defaultValue)
    {
        var uniform = values[0];
        for (var i = 1; i < values.Count; i++)
        {
            if (!ValuesEqual(uniform, values[i]))
            {
                return null;
            }
        }

        return defaultValue is null || ValuesEqual(uniform, defaultValue) ? uniform : null;
    }

    private static bool ValuesEqual(object left, object right)
        => left is double a && right is double b
            ? Math.Abs(a - b) <= NumericEqualityEpsilon
            : Equals(left, right);

    private static double[]? FindUniformOutlineDashArray(
        IReadOnlyList<ResolvedClassSymbol> symbols,
        ResolvedClassSymbol? defaultSymbol)
    {
        double[]? baseline = null;
        var hasBaseline = false;

        foreach (var symbol in defaultSymbol is { } def ? symbols.Append(def) : symbols)
        {
            if (symbol.Outline is not { } outline)
            {
                continue;
            }

            if (!hasBaseline)
            {
                hasBaseline = true;
                baseline = outline.DashArray;
                continue;
            }

            if (!DashArraysEqual(baseline, outline.DashArray))
            {
                return null;
            }
        }

        return baseline;
    }

    private static bool DashArraysEqual(double[]? left, double[]? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null || left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (Math.Abs(left[i] - right[i]) > NumericEqualityEpsilon)
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct LayerPaintTarget(
        StyleLayerDescriptor Layer,
        string SourceId,
        object ColorExpression);

    private readonly record struct PropertySelector(Func<ResolvedClassSymbol, object> Extract, object UnclassifiedFallback);

    private readonly record struct LayerTemplate(string IdSuffix, string Type, Dictionary<string, object?> Paint);

    private sealed class PropertyValueResolver(
        Func<PropertySelector, object> resolver,
        IReadOnlyList<ResolvedClassSymbol> symbols,
        ResolvedClassSymbol? defaultSymbol)
    {
        public bool HasAnyOutline { get; } = symbols.Any(symbol => symbol.Outline.HasValue)
            || defaultSymbol?.Outline.HasValue == true;

        public double[]? UniformOutlineDashArray { get; } = FindUniformOutlineDashArray(symbols, defaultSymbol);

        public object Resolve(PropertySelector selector) => resolver(selector);
    }

    private readonly record struct GeometryPaintPlan(PropertyValueResolver Resolver, double[]? UniformLineDashArray);
}
