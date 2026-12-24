// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreToGeoServicesConverter
{
    private static PerClassLookup<double>? ExtractNumericProperty(
        JsonElement paint,
        PropertyExtractTarget target,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        if (!paint.TryGetProperty(target.Property, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parsed = target.Mode == "match"
            ? ParseNumericMatch(element, target.Field)
            : ParseNumericStep(element, target.Field);

        if (parsed is null)
        {
            downgrades.Add(Downgrade(
                $"The '{target.Property}' expression cannot be mapped per class into drawingInfo; GeoServices clients draw every class with the default value."));
        }

        return parsed;
    }

    private static PerClassLookup<StyleColor>? ExtractColorProperty(
        JsonElement paint,
        PropertyExtractTarget target,
        List<UnsupportedSymbolizerInfo> downgrades)
    {
        if (!paint.TryGetProperty(target.Property, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parsed = target.Mode == "match"
            ? ParseColorMatchLookup(element, target.Field)
            : ParseColorStepLookup(element, target.Field);

        if (parsed is null)
        {
            downgrades.Add(Downgrade(
                $"The '{target.Property}' expression cannot be mapped per class into drawingInfo; GeoServices clients draw every class with the default value."));
        }

        return parsed;
    }

    private static PerClassLookup<double>? ParseNumericMatch(JsonElement expression, string expectedField)
    {
        var unwrapped = UnwrapOptionalCase(expression, "match");
        var items = unwrapped.Expression.EnumerateArray().ToArray();
        if (items.Length < 4
            || !string.Equals(OperatorOf(unwrapped.Expression), "match", StringComparison.OrdinalIgnoreCase)
            || !TryParseGetExpression(items[1], out var field)
            || !string.Equals(field, expectedField, StringComparison.Ordinal))
        {
            return null;
        }

        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 2; i < items.Length - 1; i += 2)
        {
            if (!StyleParsingHelpers.TryGetDouble(items[i + 1], out var value))
            {
                continue;
            }

            if (ReadMatchLabels(items[i]) is not { } labels)
            {
                return null;
            }

            foreach (var label in labels)
            {
                map[FormatMatchKey(label)] = value;
            }
        }

        double? fallback = unwrapped.Fallback.HasValue && StyleParsingHelpers.TryGetDouble(unwrapped.Fallback.Value, out var cf)
            ? cf
            : StyleParsingHelpers.TryGetDouble(items[^1], out var mf)
                ? mf
                : null;

        return map.Count > 0 ? new PerClassLookup<double> { ByMatchKey = map, Fallback = fallback } : null;
    }

    private static PerClassLookup<double>? ParseNumericStep(JsonElement expression, string expectedField)
    {
        var unwrapped = UnwrapOptionalCase(expression, "step");
        var items = unwrapped.Expression.EnumerateArray().ToArray();
        if (items.Length < 4
            || !string.Equals(OperatorOf(unwrapped.Expression), "step", StringComparison.OrdinalIgnoreCase)
            || !TryParseGetExpression(items[1], out var field)
            || !string.Equals(field, expectedField, StringComparison.Ordinal)
            || !StyleParsingHelpers.TryGetDouble(items[2], out var baseValue))
        {
            return null;
        }

        var values = new List<double> { baseValue };
        for (var i = 3; i < items.Length - 1; i += 2)
        {
            if (StyleParsingHelpers.TryGetDouble(items[i + 1], out var stopValue))
            {
                values.Add(stopValue);
            }
        }

        double? fallback = unwrapped.Fallback.HasValue && StyleParsingHelpers.TryGetDouble(unwrapped.Fallback.Value, out var cf)
            ? cf
            : null;

        return new PerClassLookup<double> { ByBreakIndex = values, Fallback = fallback };
    }

    private static PerClassLookup<StyleColor>? ParseColorMatchLookup(JsonElement expression, string expectedField)
    {
        if (!TryParseMatchExpression(expression, out var field, out var stops, out var fallback)
            || !string.Equals(field, expectedField, StringComparison.Ordinal))
        {
            return null;
        }

        var map = new Dictionary<string, StyleColor>(StringComparer.Ordinal);
        foreach (var stop in stops)
        {
            map[FormatObjectKey(stop.Value)] = stop.Color;
        }

        return new PerClassLookup<StyleColor> { ByMatchKey = map, Fallback = fallback };
    }

    private static PerClassLookup<StyleColor>? ParseColorStepLookup(JsonElement expression, string expectedField)
    {
        if (!TryParseStepExpression(expression, out var field, out var baseColor, out var stops, out var fallback)
            || !string.Equals(field, expectedField, StringComparison.Ordinal))
        {
            return null;
        }

        var values = new List<StyleColor>(stops.Count + 1) { baseColor };
        foreach (var stop in stops)
        {
            values.Add(stop.Color);
        }

        return new PerClassLookup<StyleColor> { ByBreakIndex = values, Fallback = fallback };
    }

    private static UnwrappedCase UnwrapOptionalCase(JsonElement expression, string innerOperator)
    {
        if (expression.ValueKind == JsonValueKind.Array
            && expression.GetArrayLength() == 4
            && string.Equals(OperatorOf(expression), "case", StringComparison.OrdinalIgnoreCase)
            && expression[2].ValueKind == JsonValueKind.Array
            && TryParseCaseInnerField(expression[2], innerOperator, out var field)
            && IsSupportedCaseGuard(expression[1], innerOperator, field))
        {
            return new UnwrappedCase(expression[2], expression[3]);
        }

        return new UnwrappedCase(expression, null);
    }

    private static string FormatObjectKey(object? value)
        => value switch
        {
            null => string.Empty,
            double number => EcmaScriptNumberFormatter.Format(number),
            bool flag => flag ? "true" : "false",
            _ => value.ToString() ?? string.Empty
        };

    private static string FormatMatchKey(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number when StyleParsingHelpers.TryGetDouble(element, out var number) =>
                EcmaScriptNumberFormatter.Format(number),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => element.GetRawText()
        };

    private static PerClassLookup<double>? TransformLookup(
        PerClassLookup<double>? lookup,
        Func<double, double> transform)
    {
        if (lookup is null)
        {
            return null;
        }

        var transformedMap = new Dictionary<string, double>(lookup.ByMatchKey.Count, StringComparer.Ordinal);
        foreach (var pair in lookup.ByMatchKey)
        {
            transformedMap[pair.Key] = transform(pair.Value);
        }

        return new PerClassLookup<double>
        {
            ByMatchKey = transformedMap,
            ByBreakIndex = lookup.ByBreakIndex.Select(transform).ToList(),
            Fallback = lookup.Fallback.HasValue ? transform(lookup.Fallback.Value) : null
        };
    }

    private static T? LookupMatch<T>(PerClassLookup<T>? lookup, string key) where T : struct
        => lookup is not null && lookup.ByMatchKey.TryGetValue(key, out var found) ? found : null;

    private static T? LookupIndex<T>(PerClassLookup<T>? lookup, int index) where T : struct
        => lookup is not null && index < lookup.ByBreakIndex.Count ? lookup.ByBreakIndex[index] : null;
}
