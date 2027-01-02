// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Nodes;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreStyleNormalizer
{
    private static bool TryValidateColorValue(JsonNode? value, string property, string layerId, out string? error)
    {
        error = null;
        if (TryGetString(value) is { Length: > 0 } color)
        {
            if (IsValidColorLiteral(color))
            {
                return true;
            }

            error = $"MapLibre style layer '{layerId}' property '{property}' must be a valid CSS color string or expression.";
            return false;
        }

        if (IsExpression(value))
        {
            return TryValidateExpression(value!, $"paint property '{property}' for MapLibre style layer '{layerId}'", out error);
        }

        error = $"MapLibre style layer '{layerId}' property '{property}' must be a color string or expression.";
        return false;
    }

    private static bool IsValidColorLiteral(string color)
    {
        var trimmed = color.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (CssNamedColors.Contains(trimmed))
        {
            return true;
        }

        if (trimmed[0] == '#')
        {
            return CssColorParser.Parse(trimmed) is not null;
        }

        return TryValidateColorFunction(trimmed);
    }

    private static bool TryValidateColorFunction(string color)
    {
        if (CssColorParser.ExtractFunctionArguments(color, "rgb") is { } rgbArguments)
        {
            return TryValidateRgbArguments(rgbArguments);
        }

        if (CssColorParser.ExtractFunctionArguments(color, "hsl") is { } hslArguments)
        {
            return TryValidateHslArguments(hslArguments);
        }

        return false;
    }

    private static bool TryValidateRgbArguments(string[] components)
    {
        if (components.Length is not (3 or 4))
        {
            return false;
        }

        return TryValidateRgbComponent(components[0]) &&
               TryValidateRgbComponent(components[1]) &&
               TryValidateRgbComponent(components[2]) &&
               (components.Length == 3 || TryValidateAlphaComponent(components[3]));
    }

    private static bool TryValidateHslArguments(string[] components)
    {
        if (components.Length is not (3 or 4))
        {
            return false;
        }

        return CssColorParser.ParseHueDegrees(components[0]) is not null &&
               TryValidatePercentageComponent(components[1]) &&
               TryValidatePercentageComponent(components[2]) &&
               (components.Length == 3 || TryValidateAlphaComponent(components[3]));
    }

    private static bool TryValidateRgbComponent(string component)
    {
        if (component.EndsWith('%'))
        {
            return TryValidatePercentageComponent(component);
        }

        return TryValidateFiniteCssNumber(component, out var value) && value is >= 0d and <= 255d;
    }

    private static bool TryValidatePercentageComponent(string component)
    {
        if (!component.EndsWith('%'))
        {
            return false;
        }

        return TryValidateFiniteCssNumber(component[..^1], out var value) && value is >= 0d and <= 100d;
    }

    private static bool TryValidateAlphaComponent(string component)
    {
        if (component.EndsWith('%'))
        {
            return TryValidatePercentageComponent(component);
        }

        return TryValidateFiniteCssNumber(component, out var value) && value is >= 0d and <= 1d;
    }

    private static bool TryValidateFiniteCssNumber(string component, out double value)
    {
        return double.TryParse(component, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value);
    }
}
