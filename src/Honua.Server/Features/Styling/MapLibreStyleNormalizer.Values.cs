// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreStyleNormalizer
{
    private static bool TryValidateOpacityValue(JsonNode? value, string property, string layerId, out string? error)
    {
        error = null;
        if (TryGetFiniteDouble(value, out var opacity))
        {
            if (opacity is < 0d or > 1d)
            {
                error = $"MapLibre style layer '{layerId}' property '{property}' must be between 0 and 1.";
                return false;
            }

            return true;
        }

        if (IsExpression(value))
        {
            return TryValidateExpression(value!, $"paint property '{property}' for MapLibre style layer '{layerId}'", out error);
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be a number or expression.";
        return false;
    }

    private static bool TryValidateNumberValue(
        JsonNode? value,
        string property,
        string layerId,
        bool allowNegative,
        out string? error)
    {
        error = null;
        if (TryGetFiniteDouble(value, out var number))
        {
            if (!allowNegative && number < 0d)
            {
                error = $"MapLibre style layer '{layerId}' property '{property}' must be non-negative.";
                return false;
            }

            return true;
        }

        if (IsExpression(value))
        {
            return TryValidateExpression(value!, $"paint/layout property '{property}' for MapLibre style layer '{layerId}'", out error);
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be a number or expression.";
        return false;
    }

    private static bool TryValidateBooleanValue(JsonNode? value, string property, string layerId, out string? error)
    {
        error = null;
        if (value is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out _))
        {
            return true;
        }

        if (IsExpression(value))
        {
            return TryValidateExpression(value!, $"paint/layout property '{property}' for MapLibre style layer '{layerId}'", out error);
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be a boolean or expression.";
        return false;
    }

    private static bool TryValidateStringValue(JsonNode? value, string property, string layerId, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(TryGetString(value)))
        {
            return true;
        }

        if (IsExpression(value))
        {
            return TryValidateExpression(value!, $"layout property '{property}' for MapLibre style layer '{layerId}'", out error);
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be a non-empty string or expression.";
        return false;
    }

    private static bool TryValidateEnumValue(
        JsonNode? value,
        string property,
        string layerId,
        string[] allowed,
        out string? error)
    {
        var text = TryGetString(value);
        if (text != null && allowed.Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            error = null;
            return true;
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be one of: {string.Join(", ", allowed)}.";
        return false;
    }

    private static bool TryValidateStringArray(
        JsonNode? value,
        string property,
        string layerId,
        out string? error)
    {
        error = null;
        var array = value as JsonArray;
        if (array is { Count: > 0 }
            && array[0] is JsonValue firstValue
            && firstValue.TryGetValue<string>(out var op)
            && string.Equals(op, "literal", StringComparison.Ordinal))
        {
            array = array.Count > 1 ? array[1] as JsonArray : null;
        }

        if (array is null)
        {
            if (IsExpression(value))
            {
                return TryValidateExpression(value!, $"layout property '{property}' for MapLibre style layer '{layerId}'", out error);
            }

            error = $"MapLibre style layer '{layerId}' property '{property}' must be an array of strings.";
            return false;
        }

        if (array.Count == 0)
        {
            error = $"MapLibre style layer '{layerId}' property '{property}' must contain at least one string.";
            return false;
        }

        if (array.Any(item => string.IsNullOrWhiteSpace(TryGetString(item))))
        {
            error = $"MapLibre style layer '{layerId}' property '{property}' must contain only non-empty strings.";
            return false;
        }

        return true;
    }

    private static bool TryValidateNumberArray(
        JsonNode? value,
        string property,
        string layerId,
        int? requiredLength,
        bool allowNegative,
        out string? error)
    {
        error = null;
        var array = value as JsonArray;
        if (array is { Count: > 0 }
            && array[0] is JsonValue firstValue
            && firstValue.TryGetValue<string>(out var op)
            && string.Equals(op, "literal", StringComparison.Ordinal))
        {
            array = array.Count > 1 ? array[1] as JsonArray : null;
        }

        if (array is null)
        {
            error = $"MapLibre style layer '{layerId}' property '{property}' must be an array of numbers.";
            return false;
        }

        if (requiredLength.HasValue && array.Count != requiredLength.Value)
        {
            error = $"MapLibre style layer '{layerId}' property '{property}' must contain {requiredLength.Value} numbers.";
            return false;
        }

        if (array.Count == 0)
        {
            error = $"MapLibre style layer '{layerId}' property '{property}' must contain at least one number.";
            return false;
        }

        if (array.Any(item => !TryGetFiniteDouble(item, out var number) || (!allowNegative && number < 0d)))
        {
            var qualifier = allowNegative ? "finite" : "non-negative";
            error = $"MapLibre style layer '{layerId}' property '{property}' must contain only {qualifier} numbers.";
            return false;
        }

        return true;
    }
}
