// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using System.Text.Json;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal static class StyleJsonUtilities
{
    public static string Serialize(Dictionary<string, object?> payload)
        => JsonSerializer.Serialize(payload, StyleJsonContext.Default.DictionaryStringObject);

    public static JsonElement? ParseJsonElement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryParseGeoServicesColor(JsonElement element, out StyleColor color)
    {
        color = default;

        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var channels = element.EnumerateArray().ToArray();
        if (channels.Length < 3)
        {
            return false;
        }

        if (!TryGetByte(channels[0], out var r)
            || !TryGetByte(channels[1], out var g)
            || !TryGetByte(channels[2], out var b))
        {
            return false;
        }

        var a = (byte)255;
        if (channels.Length >= 4 && TryGetByte(channels[3], out var alpha))
        {
            a = alpha;
        }

        color = new StyleColor(r, g, b, a);
        return true;
    }

    public static bool TryParseMapLibreColor(JsonElement element, out StyleColor color)
    {
        color = default;

        if (element.ValueKind == JsonValueKind.String)
        {
            return TryParseMapLibreColor(element.GetString(), out color);
        }

        return false;
    }

    public static bool TryParseMapLibreColor(string? text, out StyleColor color)
    {
        if (CssColorParser.Parse(text) is not { } parsed)
        {
            color = default;
            return false;
        }

        color = new StyleColor(parsed.R, parsed.G, parsed.B, parsed.A);
        return true;
    }

    // An unreadable opacity leaves the color opaque, as for scene symbology.
    public static double ClampOpacity(double value)
        => double.IsNaN(value) ? 1d : Math.Clamp(value, 0d, 1d);

    internal readonly record struct HslColor(double H, double S, double L);

    internal static StyleColor HslToRgb(HslColor hsl)
    {
        var rgb = CssColorSpace.HslToRgb(new CssHslColor(hsl.H, hsl.S, hsl.L));
        return new StyleColor(rgb.R, rgb.G, rgb.B, rgb.A);
    }

    internal static HslColor RgbToHsl(StyleColor color)
    {
        var hsl = CssColorSpace.RgbToHsl(CssRgbaColor.Opaque(color.R, color.G, color.B).WithAlpha(color.A));
        return new HslColor(hsl.H, hsl.S, hsl.L);
    }

    private static bool TryGetByte(JsonElement element, out byte value)
    {
        value = 0;

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var intValue))
        {
            value = (byte)Math.Clamp(intValue, 0, 255);
            return true;
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            value = (byte)Math.Clamp(parsed, 0, 255);
            return true;
        }

        return false;
    }
}

internal readonly record struct StyleColor(byte R, byte G, byte B, byte A)
{
    public double Alpha => A / 255d;

    public int[] ToArray() => [R, G, B, A];

    public StyleColor ApplyOpacity(double opacity)
    {
        var clamped = StyleJsonUtilities.ClampOpacity(opacity);
        var adjusted = (byte)Math.Clamp(Math.Round(A * clamped, MidpointRounding.AwayFromZero), 0, 255);
        return new StyleColor(R, G, B, adjusted);
    }

    public string ToRgbaString()
        => string.Create(CultureInfo.InvariantCulture, $"rgba({R},{G},{B},{Alpha:0.###})");
}
