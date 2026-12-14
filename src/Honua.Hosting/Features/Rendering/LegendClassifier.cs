// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;

namespace Honua.Infrastructure.Rendering;

internal readonly record struct LegendClass(
    string Label,
    ImmutableDictionary<string, object?> Properties);

internal sealed class LegendClassSet
{
    public required IReadOnlyList<LegendClass> Classes { get; init; }

    public string? Field { get; init; }

    // Callers must surface this reason instead of presenting the representative entry as a complete legend.
    public string? UnrepresentableReason { get; init; }

    public bool IsDataDriven => Field != null && UnrepresentableReason == null;
}

// A swatch is produced by feeding synthetic attributes through the same path the map uses, so the legend cannot drift from the drawing.
internal static class LegendClassifier
{
    private const string MatchOperator = "match";
    private const string StepOperator = "step";
    private const string InterpolateOperator = "interpolate";
    private const string GetOperator = "get";
    private const string CaseOperator = "case";
    private const string WithheldClassLabel = "Default";

    // Class values keyed on a withheld field (hidden, or masked for this caller) would disclose that field's values,
    // so such a style layer gets one neutral entry: its fallback swatch, labelled without the layer id a publisher may name per class.
    internal static LegendClassSet Classify(MapLibreStyleLayer styleLayer, IReadOnlySet<string> withheldFields)
    {
        ArgumentNullException.ThrowIfNull(withheldFields);
        return withheldFields.Count > 0
               && StyleTranslator.CollectReferencedFields([styleLayer]).Any(withheldFields.Contains)
            ? new LegendClassSet
            {
                Classes = [new LegendClass(WithheldClassLabel, ImmutableDictionary<string, object?>.Empty)]
            }
            : Classify(styleLayer);
    }

    internal static LegendClassSet Classify(MapLibreStyleLayer styleLayer)
    {
        var fallback = new LegendClassSet
        {
            Classes = [new LegendClass(DefaultLabel(styleLayer), ImmutableDictionary<string, object?>.Empty)]
        };

        var classifyingProperty = GetClassifyingProperty(styleLayer.Type);
        if (classifyingProperty == null || styleLayer.Paint == null)
        {
            return fallback;
        }

        if (!styleLayer.Paint.TryGetValue(classifyingProperty, out var expression) ||
            expression.Kind != MapLibreExpressionKind.Array ||
            expression.Items is not { Length: > 0 } items ||
            items[0].Kind != MapLibreExpressionKind.String)
        {
            return fallback;
        }

        items = UnwrapFieldGuard(items);
        var op = items[0].StringValue;
        return op switch
        {
            MatchOperator => ClassifyMatch(items) ?? fallback,
            StepOperator => ClassifyStep(items) ?? fallback,
            InterpolateOperator => ClassifyInterpolate(items) ?? fallback,
            _ => new LegendClassSet
            {
                Classes = fallback.Classes,
                Field = TryGetField(items.Length > 1 ? items[1] : default),
                UnrepresentableReason =
                    $"'{classifyingProperty}' uses the '{op}' expression, whose branches are arbitrary "
                    + "predicates rather than a finite set of attribute values, so it cannot be enumerated "
                    + "as discrete legend entries."
            }
        };
    }

    // Converted renderers route a missing or out-of-range field value to the fallback through
    // ["case", guard, classifier, fallback]. When the guard only tests the classifier's own field, the
    // classifier lists the classes and each class's swatch passes the guard as the map does; any other
    // predicate stays unrepresentable.
    private static MapLibreExpression[] UnwrapFieldGuard(MapLibreExpression[] items)
        => items.Length == 4
            && string.Equals(items[0].StringValue, CaseOperator, StringComparison.Ordinal)
            && items[2].Kind == MapLibreExpressionKind.Array
            && items[2].Items is { Length: > 0 } classifier
            && ClassifierField(classifier) is { } field
            && GuardsOnlyField(items[1], field)
                ? classifier
                : items;

    private static string? ClassifierField(MapLibreExpression[] classifier)
        => classifier[0].Kind != MapLibreExpressionKind.String ? null : classifier[0].StringValue switch
        {
            MatchOperator or StepOperator when classifier.Length > 1 => TryGetField(classifier[1]),
            InterpolateOperator when classifier.Length > 2 => TryGetField(classifier[2]),
            _ => null
        };

    private static bool GuardsOnlyField(MapLibreExpression guard, string field)
    {
        if (guard.Kind != MapLibreExpressionKind.Array || guard.Items is not { Length: > 0 } items)
        {
            return false;
        }

        return string.Equals(items[0].StringValue, "all", StringComparison.Ordinal)
            ? items.Length > 1 && items.Skip(1).All(condition => TestsOnlyField(condition, field))
            : TestsOnlyField(guard, field);
    }

    // ["has", field], or a comparison of the field (or its typeof) with a literal.
    private static bool TestsOnlyField(MapLibreExpression condition, string field)
    {
        if (condition.Kind != MapLibreExpressionKind.Array || condition.Items is not { } items || items.Length == 0)
        {
            return false;
        }

        var op = items[0].StringValue;
        if (string.Equals(op, "has", StringComparison.Ordinal))
        {
            return items.Length == 2 && string.Equals(items[1].StringValue, field, StringComparison.Ordinal);
        }

        return op is "==" or "!=" or ">=" or "<=" or ">" or "<"
            && items.Length == 3
            && items[2].Kind is MapLibreExpressionKind.String or MapLibreExpressionKind.Number
            && string.Equals(ReadsField(items[1]), field, StringComparison.Ordinal);
    }

    private static string? ReadsField(MapLibreExpression operand)
        => operand.Kind == MapLibreExpressionKind.Array
            && operand.Items is { Length: 2 } typeOf
            && string.Equals(typeOf[0].StringValue, "typeof", StringComparison.Ordinal)
                ? TryGetField(typeOf[1])
                : TryGetField(operand);

    private static LegendClassSet? ClassifyMatch(MapLibreExpression[] items)
    {
        // match, input, label1, output1, ..., fallback
        if (items.Length < 4)
        {
            return null;
        }

        var field = TryGetField(items[1]);
        if (field == null)
        {
            return null;
        }

        var classes = new List<LegendClass>();
        for (var i = 2; i < items.Length - 1; i += 2)
        {
            var label = items[i];
            if (label.Kind == MapLibreExpressionKind.Array && label.Items is { Length: > 0 } grouped)
            {
                foreach (var member in grouped)
                {
                    AddLiteralClass(classes, field, member);
                }

                continue;
            }

            AddLiteralClass(classes, field, label);
        }

        if (classes.Count == 0)
        {
            return null;
        }

        // The trailing fallback arm is reachable for any value outside the labels
        // above; an attribute absent from the synthetic properties selects it.
        classes.Add(new LegendClass("Other", ImmutableDictionary<string, object?>.Empty));

        return new LegendClassSet { Classes = classes, Field = field };
    }

    private static LegendClassSet? ClassifyStep(MapLibreExpression[] items)
    {
        // step, input, default, stop1, output1, stop2, output2, ...
        if (items.Length < 4)
        {
            return null;
        }

        var field = TryGetField(items[1]);
        if (field == null)
        {
            return null;
        }

        var stops = new List<double>();
        for (var i = 3; i < items.Length - 1; i += 2)
        {
            if (items[i].Kind != MapLibreExpressionKind.Number)
            {
                return null;
            }

            stops.Add(items[i].NumberValue);
        }

        if (stops.Count == 0)
        {
            return null;
        }

        var classes = new List<LegendClass>
        {
            // Below the first stop the "step" default arm applies. Any value strictly
            // below stop1 selects it; the evaluator compares with >=, so stop1 - 1 is safe.
            new(
                $"< {FormatNumber(stops[0])}",
                PropertiesFor(field, stops[0] - 1))
        };

        for (var i = 0; i < stops.Count; i++)
        {
            var label = i == stops.Count - 1
                ? $">= {FormatNumber(stops[i])}"
                : $"{FormatNumber(stops[i])} - {FormatNumber(stops[i + 1])}";
            classes.Add(new LegendClass(label, PropertiesFor(field, stops[i])));
        }

        return new LegendClassSet { Classes = classes, Field = field };
    }

    // An interpolate ramp is sampled at its stops because those inputs resolve exactly and the curve between them is not a legend class.
    private static LegendClassSet? ClassifyInterpolate(MapLibreExpression[] items)
    {
        // interpolate, ["linear"], input, stop1, output1, stop2, output2, ...
        if (items.Length < 5)
        {
            return null;
        }

        var field = TryGetField(items[2]);
        if (field == null)
        {
            return null;
        }

        var classes = new List<LegendClass>();
        for (var i = 3; i < items.Length - 1; i += 2)
        {
            if (items[i].Kind != MapLibreExpressionKind.Number)
            {
                // MapLibre requires numeric interpolate stops; anything else is a style we
                // cannot enumerate rather than one we can sample.
                return null;
            }

            var stop = items[i].NumberValue;
            classes.Add(new LegendClass(FormatNumber(stop), PropertiesFor(field, stop)));
        }

        return classes.Count == 0
            ? null
            : new LegendClassSet { Classes = classes, Field = field };
    }

    private static void AddLiteralClass(List<LegendClass> classes, string field, MapLibreExpression label)
    {
        switch (label.Kind)
        {
            case MapLibreExpressionKind.String when label.StringValue != null:
                classes.Add(new LegendClass(label.StringValue, PropertiesFor(field, label.StringValue)));
                break;
            case MapLibreExpressionKind.Number:
                classes.Add(new LegendClass(FormatNumber(label.NumberValue), PropertiesFor(field, label.NumberValue)));
                break;
            case MapLibreExpressionKind.Boolean:
                classes.Add(new LegendClass(
                    label.BoolValue ? "true" : "false",
                    PropertiesFor(field, label.BoolValue)));
                break;
        }
    }

    private static ImmutableDictionary<string, object?> PropertiesFor(string field, object? value)
        => ImmutableDictionary<string, object?>.Empty.Add(field, value);

    private static string? GetClassifyingProperty(string? layerType) => layerType switch
    {
        "fill" => "fill-color",
        "line" => "line-color",
        "circle" => "circle-color",
        _ => null
    };

    private static string? TryGetField(MapLibreExpression expression)
    {
        if (expression.Kind != MapLibreExpressionKind.Array || expression.Items is not { Length: > 0 } items)
        {
            return null;
        }

        if (items[0].Kind != MapLibreExpressionKind.String)
        {
            return null;
        }

        if (string.Equals(items[0].StringValue, GetOperator, StringComparison.Ordinal))
        {
            return items.Length > 1 && items[1].Kind == MapLibreExpressionKind.String
                ? items[1].StringValue
                : null;
        }

        // Unwrap the coercion wrappers Studio emits around a plain attribute read
        // (["to-string", ["get", "kind"]]); anything else is not a bare attribute.
        if (items.Length == 2 &&
            (string.Equals(items[0].StringValue, "to-string", StringComparison.Ordinal) ||
             string.Equals(items[0].StringValue, "to-number", StringComparison.Ordinal)))
        {
            return TryGetField(items[1]);
        }

        return null;
    }

    private static string DefaultLabel(MapLibreStyleLayer styleLayer)
        => styleLayer.Id ?? styleLayer.Type ?? "Default";

    private static string FormatNumber(double value)
        => value.ToString("0.####", CultureInfo.InvariantCulture);
}
