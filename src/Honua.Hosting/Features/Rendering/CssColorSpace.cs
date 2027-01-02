// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Rendering;

internal readonly record struct CssRgbaColor
{
    public byte R { get; init; }
    public byte G { get; init; }
    public byte B { get; init; }
    public byte A { get; init; }

    public static CssRgbaColor Transparent => new() { R = 0, G = 0, B = 0, A = 0 };

    public static CssRgbaColor Opaque(byte r, byte g, byte b) => new() { R = r, G = g, B = b, A = 255 };

    public CssRgbaColor WithAlpha(byte alpha) => this with { A = alpha };
}

internal readonly record struct CssHslColor(double H, double S, double L);

internal static class CssColorSpace
{
    public static double NormalizeHueDegrees(double degrees)
    {
        var modulo = degrees % 360d;
        return modulo < 0d ? modulo + 360d : modulo;
    }

    public static CssRgbaColor HslToRgb(CssHslColor hsl)
    {
        var saturation = Math.Clamp(hsl.S, 0d, 1d);
        var lightness = Math.Clamp(hsl.L, 0d, 1d);
        if (saturation < double.Epsilon)
        {
            var grey = ToChannelByte(lightness);
            return CssRgbaColor.Opaque(grey, grey, grey);
        }

        var q = lightness < 0.5d
            ? lightness * (1d + saturation)
            : lightness + saturation - (lightness * saturation);
        var p = (2d * lightness) - q;
        var hueNormalized = NormalizeHueDegrees(hsl.H) / 360d;

        var r = HueToChannel(p, q, hueNormalized + (1d / 3d));
        var g = HueToChannel(p, q, hueNormalized);
        var b = HueToChannel(p, q, hueNormalized - (1d / 3d));

        return CssRgbaColor.Opaque(ToChannelByte(r), ToChannelByte(g), ToChannelByte(b));
    }

    public static CssHslColor RgbToHsl(CssRgbaColor color)
    {
        var r = color.R / 255d;
        var g = color.G / 255d;
        var b = color.B / 255d;

        var maxChannel = Math.Max(color.R, Math.Max(color.G, color.B));
        var minChannel = Math.Min(color.R, Math.Min(color.G, color.B));
        var max = maxChannel / 255d;
        var min = minChannel / 255d;
        var lightness = (max + min) / 2d;

        if (maxChannel == minChannel)
        {
            return new CssHslColor(0d, 0d, lightness);
        }

        var delta = max - min;
        var saturation = lightness > 0.5d
            ? delta / (2d - max - min)
            : delta / (max + min);

        double hue;
        if (maxChannel == color.R)
        {
            hue = ((g - b) / delta) + (g < b ? 6d : 0d);
        }
        else if (maxChannel == color.G)
        {
            hue = ((b - r) / delta) + 2d;
        }
        else
        {
            hue = ((r - g) / delta) + 4d;
        }

        return new CssHslColor(hue * 60d, saturation, lightness);
    }

    private static double HueToChannel(double p, double q, double t)
    {
        if (t < 0d)
        {
            t += 1d;
        }

        if (t > 1d)
        {
            t -= 1d;
        }

        if (t < 1d / 6d)
        {
            return p + ((q - p) * 6d * t);
        }

        if (t < 1d / 2d)
        {
            return q;
        }

        if (t < 2d / 3d)
        {
            return p + ((q - p) * ((2d / 3d) - t) * 6d);
        }

        return p;
    }

    private static byte ToChannelByte(double normalized)
        => (byte)Math.Clamp(Math.Round(normalized * 255d, MidpointRounding.AwayFromZero), 0d, 255d);
}
