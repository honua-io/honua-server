// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Styling.Domain;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal sealed record DrawingInfoConversion(string DrawingInfoJson, IReadOnlyList<UnsupportedSymbolizerInfo> Downgrades)
{
    public static DrawingInfoConversion Default(StyleLayerDescriptor layer)
        => new(StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultDrawingInfo(layer)), []);
}

internal readonly record struct FilteredLayerScan(JsonElement Layers, JsonElement PrimaryLayer, StyleLayerDescriptor Descriptor);

// A categorised style (one SLD rule per class) arrives as one filtered MapLibre layer per class.
// drawingInfo has a single renderer, so the classes fold into uniqueValueInfos or classBreakInfos
// when every filter tests one field; anything else is reported instead of silently drawing one symbol.
internal static partial class MapLibreToGeoServicesConverter
{
    private readonly record struct FilteredRule(JsonElement? Filter, StyleColor Color);

    private readonly record struct FoldedLayer(JsonElement Layer)
    {
        public bool OmitDefaultSymbol { get; init; }
    }

    private sealed record RuleSplit
    {
        public required List<FilteredRule> Classes { get; init; }

        public required string FallbackColor { get; init; }

        public bool HasDefaultRule { get; init; }
    }

    private readonly record struct RangeBound
    {
        public double Value { get; init; }

        public bool Inclusive { get; init; }
    }

    private readonly record struct RangeRule
    {
        public required string Field { get; init; }

        public RangeBound? Lower { get; init; }

        public RangeBound? Upper { get; init; }

        public required string Color { get; init; }
    }

    private readonly record struct FieldComparison(string Field, string Operator, JsonElement Value);

    private static FoldedLayer FoldFilteredLayers(FilteredLayerScan scan, List<UnsupportedSymbolizerInfo> downgrades)
    {
        var layers = CollectSameTypeLayers(scan);
        if (layers.Any(layer => layer.TryGetProperty("minzoom", out _) || layer.TryGetProperty("maxzoom", out _)))
        {
            downgrades.Add(Downgrade("Scale-dependent rules draw at every scale in GeoServices clients; drawingInfo carries no scale range."));
        }

        var colorProperty = PrimaryColorProperty(scan.Descriptor.GeometryType);
        var rules = ReadFilteredRules(layers, colorProperty);
        if (layers.Count == 1 && !layers[0].TryGetProperty("filter", out _))
        {
            return new FoldedLayer(scan.PrimaryLayer);
        }

        if (rules is not null
            && SplitDefaultRule(rules) is { } split
            && (FoldUniqueValues(split) ?? FoldClassRanges(split)) is { } foldedColor)
        {
            if (HasPerClassPaint(layers, colorProperty))
            {
                downgrades.Add(Downgrade(
                    "Classes differ in width, size, opacity or outline; the GeoServices renderer draws every class with the first class's values."));
            }

            return new FoldedLayer(WithColor(scan.PrimaryLayer, colorProperty, foldedColor))
            {
                OmitDefaultSymbol = !split.HasDefaultRule
            };
        }

        downgrades.Add(Downgrade(
            "Layer filters that do not each test one field for equality or a numeric range cannot become a GeoServices renderer; GeoServices clients draw every feature with the first layer's symbol."));
        return new FoldedLayer(scan.PrimaryLayer);
    }

    private static void RecordUnrepresentableColor(
        JsonElement drawnLayer,
        StyleLayerDescriptor descriptor,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        if (!TryGetPaintProperty(drawnLayer, out var paint)
            || !paint.TryGetProperty(PrimaryColorProperty(descriptor.GeometryType), out var color)
            || color.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var expression = OperatorOf(color) == "case" && color.GetArrayLength() == 4 ? color[2] : color;
        if (OperatorOf(expression) is not ("match" or "step") and var op)
        {
            downgrades.Add(Downgrade(
                $"The '{op}' colour expression has no GeoServices renderer equivalent; GeoServices clients draw the default symbol."));
        }
    }

    private static string? OperatorOf(JsonElement? expression)
        => expression is { ValueKind: JsonValueKind.Array } array
            && array.GetArrayLength() > 0
            && array[0].ValueKind == JsonValueKind.String
                ? array[0].GetString()
                : null;

    private static UnsupportedSymbolizerInfo Downgrade(string guidance)
        => new()
        {
            Code = StyleErrorCodes.DrawingInfoDowngraded,
            SymbolizerType = "drawingInfo",
            Guidance = guidance
        };

    private static string PrimaryColorProperty(GeometryType geometryType) => geometryType switch
    {
        GeometryType.Point or GeometryType.MultiPoint => "circle-color",
        GeometryType.LineString or GeometryType.MultiLineString => "line-color",
        _ => "fill-color"
    };

    private static List<JsonElement> CollectSameTypeLayers(FilteredLayerScan scan)
    {
        var primaryType = GetLayerString(scan.PrimaryLayer, "type");
        return
        [
            .. scan.Layers.EnumerateArray().Where(candidate =>
                candidate.ValueKind == JsonValueKind.Object
                && string.Equals(GetLayerString(candidate, "type"), primaryType, StringComparison.OrdinalIgnoreCase)
                && MatchesSelectedSource(candidate, scan.Descriptor))
        ];
    }

    private static bool HasPerClassPaint(List<JsonElement> layers, string colorProperty)
        => layers.Select(layer => TryGetPaintProperty(layer, out var paint)
                ? string.Join('|', paint.EnumerateObject()
                    .Where(property => property.Name != colorProperty)
                    .OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => property.Name + "=" + property.Value.GetRawText()))
                : string.Empty)
            .Distinct(StringComparer.Ordinal)
            .Count() > 1;

    private static List<FilteredRule>? ReadFilteredRules(List<JsonElement> layers, string colorProperty)
    {
        var rules = new List<FilteredRule>();
        foreach (var layer in layers)
        {
            if (!TryGetPaintProperty(layer, out var paint)
                || !paint.TryGetProperty(colorProperty, out var colorElement)
                || !StyleJsonUtilities.TryParseMapLibreColor(colorElement, out var color))
            {
                return null;
            }

            rules.Add(new FilteredRule(layer.TryGetProperty("filter", out var filter) ? filter : null, color));
        }

        return rules;
    }

    // An SLD ElseFilter (the negation of its sibling filters) draws the features no class matches.
    // Any other unfiltered or negated rule overlaps the classes, which one renderer cannot express.
    private static RuleSplit? SplitDefaultRule(List<FilteredRule> rules)
    {
        var defaults = rules.Where(rule => OperatorOf(rule.Filter) == "!").ToList();
        var classes = rules.Where(rule => rule.Filter is not null && OperatorOf(rule.Filter) != "!").ToList();
        if (defaults.Count + classes.Count != rules.Count
            || defaults.Count > 1
            || classes.Count == 0
            || (defaults.Count == 1 && !NegatesEvery(defaults[0].Filter!.Value, classes)))
        {
            return null;
        }

        return new RuleSplit
        {
            Classes = classes,
            FallbackColor = defaults.Count == 1 ? defaults[0].Color.ToRgbaString() : StyleDefaults.NoSymbolColor,
            HasDefaultRule = defaults.Count == 1
        };
    }

    private static bool NegatesEvery(JsonElement negation, List<FilteredRule> classes)
    {
        var negated = negation[1];
        List<string> negatedFilters = classes.Count == 1
            ? [negated.GetRawText()]
            : OperatorOf(negated) == "any" ? negated.EnumerateArray().Skip(1).Select(filter => filter.GetRawText()).ToList() : [];
        return negatedFilters.Order(StringComparer.Ordinal)
            .SequenceEqual(classes.Select(rule => rule.Filter!.Value.GetRawText()).Order(StringComparer.Ordinal));
    }

    private static List<object?>? FoldUniqueValues(RuleSplit split)
    {
        string? field = null;
        var match = new List<object?> { "match" };
        var seenValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in split.Classes)
        {
            if (ParseComparison(rule.Filter!.Value) is not { Operator: "==" } comparison
                || CategoryValue(comparison.Value) is not { } value
                || (field is not null && field != comparison.Field)
                || !seenValues.Add(value))
            {
                return null;
            }

            field = comparison.Field;
            match.Add(value);
            match.Add(rule.Color.ToRgbaString());
        }

        match.Insert(1, new object?[] { "to-string", new object?[] { "get", field } });
        match.Add(split.FallbackColor);
        return ["case", StyleDefaults.BuildNonNullFieldGuard(field!), match, split.FallbackColor];
    }

    private static string? CategoryValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => EcmaScriptNumberFormatter.Format(value.GetDouble()),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    private static List<object?>? FoldClassRanges(RuleSplit split)
    {
        var ranges = new List<RangeRule>();
        foreach (var rule in split.Classes)
        {
            if (ParseRange(rule.Filter!.Value, rule.Color.ToRgbaString()) is not { } range
                || (ranges.Count > 0 && ranges[0].Field != range.Field))
            {
                return null;
            }

            ranges.Add(range);
        }

        ranges.Sort((left, right) => (left.Lower?.Value ?? double.MinValue).CompareTo(right.Lower?.Value ?? double.MinValue));
        var minValue = ranges[0].Lower is { } lower ? (lower.Inclusive ? lower.Value : Math.BitIncrement(lower.Value)) : (double?)null;
        if (ranges.Count < 2
            || ranges.Any(range => !double.IsFinite(range.Lower?.Value ?? 0d) || !double.IsFinite(range.Upper?.Value ?? 0d))
            || BuildClassRanges(ranges) is not { } classes
            || !double.IsFinite(minValue ?? 0d)
            || classes.Any(range => !double.IsFinite(range.MaxValue) || !double.IsFinite(range.ExclusiveLowerBound ?? 0d)))
        {
            return null;
        }

        return ClassBreakExpression.Build(new ClassBreakLayout
        {
            Field = ranges[0].Field,
            Classes = classes,
            MinValue = minValue,
            FallbackColor = split.FallbackColor,
        });
    }

    // Classes must follow one another without overlapping; two rules sharing an inclusive boundary
    // (PropertyIsBetween 0-100 then 100-200) give the boundary to the lower class, as GeoServices does.
    private static List<ClassRange>? BuildClassRanges(List<RangeRule> ranges)
    {
        var classes = new List<ClassRange>();
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            if ((range.Upper is null && i < ranges.Count - 1) || (range.Lower is null && i > 0))
            {
                return null;
            }

            var maxValue = range.Upper is { } upper ? (upper.Inclusive ? upper.Value : Math.BitDecrement(upper.Value)) : double.MaxValue;
            double? exclusiveLower = range.Lower is { } lower ? (lower.Inclusive ? Math.BitDecrement(lower.Value) : lower.Value) : null;
            if (i > 0 && exclusiveLower < classes[^1].MaxValue)
            {
                if (range.Lower!.Value.Value < classes[^1].MaxValue)
                {
                    return null;
                }

                exclusiveLower = classes[^1].MaxValue;
            }

            classes.Add(new ClassRange(i == 0 ? null : exclusiveLower, maxValue, range.Color));
        }

        return classes;
    }

    private static RangeRule? ParseRange(JsonElement filter, string color)
    {
        List<JsonElement> comparisons = OperatorOf(filter) == "all" && filter.GetArrayLength() is 2 or 3
            ? filter.EnumerateArray().Skip(1).ToList()
            : [filter];

        string? field = null;
        RangeBound? lower = null;
        RangeBound? upper = null;
        foreach (var element in comparisons)
        {
            if (ParseComparison(element) is not { } comparison
                || comparison.Value.ValueKind != JsonValueKind.Number
                || (field is not null && field != comparison.Field))
            {
                return null;
            }

            field = comparison.Field;
            var bound = new RangeBound { Value = comparison.Value.GetDouble(), Inclusive = comparison.Operator is ">=" or "<=" };
            switch (comparison.Operator)
            {
                case ">" or ">=" when lower is null:
                    lower = bound;
                    break;
                case "<" or "<=" when upper is null:
                    upper = bound;
                    break;
                default:
                    return null;
            }
        }

        return field is null ? null : new RangeRule { Field = field, Lower = lower, Upper = upper, Color = color };
    }

    private static FieldComparison? ParseComparison(JsonElement comparison)
    {
        if (OperatorOf(comparison) is not ("==" or ">" or ">=" or "<" or "<=") || comparison.GetArrayLength() != 3
            || !TryParseGetExpression(comparison[1], out var field))
        {
            return null;
        }

        return new FieldComparison(field, comparison[0].GetString()!, comparison[2]);
    }

    private static JsonElement WithColor(JsonElement layer, string colorProperty, List<object?> color)
    {
        var node = JsonNode.Parse(layer.GetRawText())!.AsObject();
        node.Remove("filter");
        if (node["paint"] is not JsonObject paint)
        {
            paint = [];
            node["paint"] = paint;
        }

        paint[colorProperty] = JsonSerializer.SerializeToNode(color, StyleJsonContext.Default.ListObject);
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
