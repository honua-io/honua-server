// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreStyleNormalizer
{
    private static bool IsExpression(JsonNode? value)
        => value is JsonArray { Count: > 0 } array
            && TryGetString(array[0]) is { } op
            && ExpressionOperators.Contains(op);

    private static bool TryValidateExpression(JsonNode expressionNode, string context, out string? error)
    {
        using var document = JsonDocument.Parse(expressionNode.ToJsonString());
        return TryValidateExpression(document.RootElement, context, out error);
    }

    private static bool TryValidateExpression(JsonElement expression, string context, out string? error)
    {
        error = null;
        switch (expression.ValueKind)
        {
            case JsonValueKind.String:
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.Array:
                return TryValidateExpressionArray(expression, context, out error);
            default:
                error = $"MapLibre expression in {context} must be a literal or expression array.";
                return false;
        }
    }

    private static bool TryValidateExpressionArray(JsonElement expression, string context, out string? error)
    {
        error = null;
        var items = expression.EnumerateArray().ToArray();
        if (items.Length == 0)
        {
            error = $"MapLibre expression in {context} must not be an empty array.";
            return false;
        }

        if (items[0].ValueKind != JsonValueKind.String)
        {
            error = $"MapLibre expression in {context} must start with an operator string.";
            return false;
        }

        var op = items[0].GetString();
        if (string.IsNullOrWhiteSpace(op) || !ExpressionOperators.Contains(op))
        {
            error = $"MapLibre expression in {context} uses unsupported operator '{op}'.";
            return false;
        }

        return op switch
        {
            "get" or "has" => TryValidateGetOrHasExpression(items, context, op, out error),
            "!" or "downcase" or "length" or "to-number" or "to-string" or "typeof" => TryValidateFixedArityExpression(items, context, op, 2, out error),
            "==" or "!=" or "<" or "<=" or ">" or ">=" or "in" => TryValidateFixedArityExpression(items, context, op, 3, out error),
            "index-of" or "slice" => (error = ValidateBoundedArityExpression(items, context, 3..4)) is null,
            "case" => TryValidateCaseExpression(items, context, out error),
            "match" => TryValidateMatchExpression(items, context, out error),
            "step" => TryValidateStepExpression(items, context, out error),
            "interpolate" => TryValidateInterpolateExpression(items, context, out error),
            "literal" => TryValidateFixedArityExpression(items, context, op, 2, validateChildren: false, out error),
            "all" or "any" or "coalesce" or "concat" => TryValidateVariadicExpression(items, context, op, 2, out error),
            "+" or "-" or "*" or "/" => TryValidateVariadicExpression(items, context, op, 3, out error),
            _ => true
        };
    }

    private static bool TryValidateGetOrHasExpression(JsonElement[] items, string context, string op, out string? error)
    {
        error = null;
        if (items.Length != 2 || items[1].ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(items[1].GetString()))
        {
            error = $"MapLibre expression '{op}' in {context} must have a single string field argument.";
            return false;
        }

        return true;
    }

    private static bool TryValidateFixedArityExpression(
        JsonElement[] items,
        string context,
        string op,
        int expectedLength,
        out string? error)
        => TryValidateFixedArityExpression(items, context, op, expectedLength, validateChildren: true, out error);

    private static bool TryValidateFixedArityExpression(
        JsonElement[] items,
        string context,
        string op,
        int expectedLength,
        bool validateChildren,
        out string? error)
    {
        if (items.Length != expectedLength)
        {
            error = $"MapLibre expression '{op}' in {context} must have {expectedLength - 1} argument(s).";
            return false;
        }

        error = null;
        if (!validateChildren)
        {
            return true;
        }

        for (var i = 1; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateVariadicExpression(
        JsonElement[] items,
        string context,
        string op,
        int minLength,
        out string? error)
    {
        if (items.Length < minLength)
        {
            error = $"MapLibre expression '{op}' in {context} must have at least {minLength - 1} argument(s).";
            return false;
        }

        error = null;
        for (var i = 1; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ValidateBoundedArityExpression(JsonElement[] items, string context, Range lengthRange)
    {
        var minLength = lengthRange.Start.Value;
        var maxLength = lengthRange.End.Value;
        if (items.Length < minLength || items.Length > maxLength)
        {
            var op = items[0].GetString();
            return $"MapLibre expression '{op}' in {context} must have between {minLength - 1} and {maxLength - 1} argument(s).";
        }

        for (var i = 1; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out var childError))
            {
                return childError;
            }
        }

        return null;
    }

    private static bool TryValidateCaseExpression(JsonElement[] items, string context, out string? error)
    {
        if (items.Length < 4 || items.Length % 2 != 0)
        {
            error = $"MapLibre expression 'case' in {context} must include condition/result pairs and a fallback.";
            return false;
        }

        error = null;
        for (var i = 1; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateMatchExpression(JsonElement[] items, string context, out string? error)
    {
        if (items.Length < 5 || items.Length % 2 == 0)
        {
            error = $"MapLibre expression 'match' in {context} must include labels, outputs, and a fallback.";
            return false;
        }

        if (!TryValidateExpression(items[1], context, out error))
        {
            return false;
        }

        for (var i = 2; i < items.Length - 1; i += 2)
        {
            error = ValidateMatchLabel(items[i], context);
            if (error is not null || !TryValidateExpression(items[i + 1], context, out error))
            {
                return false;
            }
        }

        return TryValidateExpression(items[^1], context, out error);
    }

    private static string? ValidateMatchLabel(JsonElement label, string context)
    {
        if (IsMatchLabelScalar(label)
            || (label.ValueKind == JsonValueKind.Array
                && label.GetArrayLength() > 0
                && label.EnumerateArray().All(IsMatchLabelScalar)))
        {
            return null;
        }

        return $"MapLibre expression 'match' labels in {context} must be literal scalars or non-empty arrays of literal scalars.";
    }

    internal static bool IsMatchLabelScalar(JsonElement element)
        => element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private static bool TryValidateStepExpression(JsonElement[] items, string context, out string? error)
    {
        if (items.Length < 5 || (items.Length - 3) % 2 != 0)
        {
            error = $"MapLibre expression 'step' in {context} must include input, default output, and stop/output pairs.";
            return false;
        }

        error = null;
        for (var i = 1; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateInterpolateExpression(JsonElement[] items, string context, out string? error)
    {
        if (items.Length < 5 || (items.Length - 3) % 2 != 0)
        {
            error = $"MapLibre expression 'interpolate' in {context} must include interpolation, input, and stop/output pairs.";
            return false;
        }

        if (!TryValidateInterpolationSpec(items[1], context, out error)
            || !TryValidateExpression(items[2], context, out error))
        {
            return false;
        }

        for (var i = 3; i < items.Length; i++)
        {
            if (!TryValidateExpression(items[i], context, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateInterpolationSpec(JsonElement spec, string context, out string? error)
    {
        var items = spec.ValueKind == JsonValueKind.Array ? spec.EnumerateArray().ToArray() : [];
        if (items.Length == 0 || items[0].ValueKind != JsonValueKind.String)
        {
            error = $"MapLibre expression 'interpolate' in {context} must include an interpolation spec.";
            return false;
        }

        var interpolation = items[0].GetString();
        if (interpolation == "linear" && items.Length == 1)
        {
            error = null;
            return true;
        }

        if (interpolation == "exponential"
            && items.Length == 2
            && items[1].ValueKind == JsonValueKind.Number
            && items[1].TryGetDouble(out var baseValue)
            && double.IsFinite(baseValue)
            && baseValue > 0d)
        {
            error = null;
            return true;
        }

        error = $"MapLibre expression 'interpolate' in {context} has an invalid interpolation spec.";
        return false;
    }

    private static JsonObject BuildSourceNode(int layerId)
    {
        return new JsonObject
        {
            ["type"] = "vector",
            ["tiles"] = new JsonArray(StyleDefaults.GetTileUrl(layerId)),
            ["minzoom"] = 0,
            ["maxzoom"] = 22
        };
    }

    private static bool TryGetVersion(JsonObject root, out int version)
    {
        version = 0;

        if (root["version"] is not JsonNode versionNode)
        {
            return false;
        }

        if (versionNode is JsonValue valueNode && valueNode.TryGetValue<int>(out var parsed))
        {
            version = parsed;
            return true;
        }

        if (versionNode is JsonValue stringNode && stringNode.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedText))
        {
            version = parsedText;
            return true;
        }

        return false;
    }

    private static bool TryGetFiniteDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<double>(out var parsed)
            && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        if (jsonValue.TryGetValue<int>(out var intValue))
        {
            value = intValue;
            return true;
        }

        if (jsonValue.TryGetValue<long>(out var longValue))
        {
            value = longValue;
            return true;
        }

        return false;
    }

    private static string? TryGetString(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }
}
