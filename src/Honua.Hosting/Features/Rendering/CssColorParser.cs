// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Infrastructure.Rendering;

internal static class CssColorParser
{
    private static readonly string[] HueUnitSuffixes = ["deg", "grad", "rad", "turn"];

    private enum ChannelScale
    {
        Number,
        FractionalNumber,
        Percent
    }

    private readonly record struct CssChannelToken(double Value, ChannelScale Scale);

    public static CssRgbaColor? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed[0] == '#')
        {
            return ParseHexColor(trimmed);
        }

        if (trimmed.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
        {
            return ParseRgbColor(trimmed);
        }

        if (trimmed.StartsWith("hsl", StringComparison.OrdinalIgnoreCase))
        {
            return ParseHslColor(trimmed);
        }

        return CssNamedColors.Find(trimmed);
    }

    private static CssRgbaColor? ParseHexColor(ReadOnlySpan<char> text)
    {
        var hex = text[1..];
        return hex.Length switch
        {
            3 or 4 => ParseShortHexColor(hex),
            6 or 8 => ParseLongHexColor(hex),
            _ => null
        };
    }

    private static CssRgbaColor? ParseShortHexColor(ReadOnlySpan<char> hex)
    {
        if (ParseHexNibble(hex[0]) is not { } r
            || ParseHexNibble(hex[1]) is not { } g
            || ParseHexNibble(hex[2]) is not { } b)
        {
            return null;
        }

        var a = hex.Length == 4 ? ParseHexNibble(hex[3]) : 15;
        return a is { } alpha
            ? CssRgbaColor.Opaque((byte)(r * 17), (byte)(g * 17), (byte)(b * 17)).WithAlpha((byte)(alpha * 17))
            : null;
    }

    private static CssRgbaColor? ParseLongHexColor(ReadOnlySpan<char> hex)
    {
        if (ParseHexByte(hex[0], hex[1]) is not { } r
            || ParseHexByte(hex[2], hex[3]) is not { } g
            || ParseHexByte(hex[4], hex[5]) is not { } b)
        {
            return null;
        }

        var a = hex.Length == 8 ? ParseHexByte(hex[6], hex[7]) : (byte)255;
        return a is { } alpha ? CssRgbaColor.Opaque(r, g, b).WithAlpha(alpha) : null;
    }

    private static byte? ParseHexByte(char high, char low)
        => ParseHexNibble(high) is { } hi && ParseHexNibble(low) is { } lo
            ? (byte)((hi << 4) | lo)
            : null;

    private static int? ParseHexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => null
    };

    private static CssRgbaColor? ParseRgbColor(string text)
    {
        var parts = ExtractFunctionArguments(text, "rgb");
        if (parts is null || parts.Length is < 3 or > 4)
        {
            return null;
        }

        if (ParseColorChannel(parts[0]) is not { } r
            || ParseColorChannel(parts[1]) is not { } g
            || ParseColorChannel(parts[2]) is not { } b)
        {
            return null;
        }

        var a = parts.Length == 4 ? ParseAlphaChannel(parts[3]) : (byte)255;
        return a is { } alpha ? CssRgbaColor.Opaque(r, g, b).WithAlpha(alpha) : null;
    }

    private static CssRgbaColor? ParseHslColor(string text)
    {
        var parts = ExtractFunctionArguments(text, "hsl");
        if (parts is null || parts.Length is < 3 or > 4)
        {
            return null;
        }

        if (ParseHueChannel(parts[0]) is not { } hueDegrees
            || ParsePercentageChannel(parts[1]) is not { } saturation
            || ParsePercentageChannel(parts[2]) is not { } lightness)
        {
            return null;
        }

        var a = parts.Length == 4 ? ParseAlphaChannel(parts[3]) : (byte)255;
        if (a is not { } alpha)
        {
            return null;
        }

        var rgb = CssColorSpace.HslToRgb(
            new CssHslColor(CssColorSpace.NormalizeHueDegrees(hueDegrees), saturation, lightness));
        return rgb.WithAlpha(alpha);
    }

    private static string[]? ExtractFunctionArguments(string text, string baseName)
    {
        var start = text.IndexOf('(');
        if (start <= 0 || text[^1] != ')' || text.IndexOf(')', start + 1) != text.Length - 1)
        {
            return null;
        }

        var prefix = text.AsSpan(0, start).Trim();
        var isBase = prefix.Equals(baseName, StringComparison.OrdinalIgnoreCase);
        var isAlpha = prefix.Length == baseName.Length + 1
            && prefix.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
            && char.ToLowerInvariant(prefix[^1]) == 'a';
        if (!isBase && !isAlpha)
        {
            return null;
        }

        var body = text[(start + 1)..^1].Trim();
        if (body.Length == 0)
        {
            return null;
        }

        return body.Contains(',')
            ? body.Split(',', StringSplitOptions.TrimEntries)
            : SplitSpaceSyntaxArguments(body);
    }

    private static string[]? SplitSpaceSyntaxArguments(string body)
    {
        var slashIndex = body.IndexOf('/');
        if (slashIndex < 0)
        {
            var tokens = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length == 3 ? tokens : null;
        }

        if (body.IndexOf('/', slashIndex + 1) >= 0)
        {
            return null;
        }

        var channels = body[..slashIndex].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var alphaTokens = body[(slashIndex + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return channels.Length == 3 && alphaTokens.Length == 1
            ? [channels[0], channels[1], channels[2], alphaTokens[0]]
            : null;
    }

    private static double? ParseHueChannel(string input)
    {
        var trimmed = input.Trim();
        var matchedUnit = HueUnitSuffixes
            .FirstOrDefault(candidate => trimmed.EndsWith(candidate, StringComparison.OrdinalIgnoreCase));
        var unit = matchedUnit ?? "deg";
        if (matchedUnit is not null)
        {
            trimmed = trimmed[..^matchedUnit.Length].TrimEnd();
        }

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed))
        {
            return null;
        }

        return unit switch
        {
            "grad" => parsed * 0.9d,
            "rad" => parsed * (180d / Math.PI),
            "turn" => parsed * 360d,
            _ => parsed
        };
    }

    private static double? ParsePercentageChannel(string input)
    {
        var trimmed = input.Trim();
        if (!trimmed.EndsWith('%'))
        {
            return null;
        }

        if (!double.TryParse(
                trimmed.AsSpan(0, trimmed.Length - 1),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed)
            || !double.IsFinite(parsed))
        {
            return null;
        }

        return Math.Clamp(parsed / 100d, 0d, 1d);
    }

    private static CssChannelToken? ParseChannelToken(string input)
    {
        var trimmed = input.Trim();
        var isPercent = trimmed.EndsWith('%');
        if (isPercent)
        {
            trimmed = trimmed.TrimEnd('%');
        }

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed))
        {
            return null;
        }

        var scale = isPercent
            ? ChannelScale.Percent
            : trimmed.Contains('.', StringComparison.Ordinal)
                ? ChannelScale.FractionalNumber
                : ChannelScale.Number;
        return new CssChannelToken(parsed, scale);
    }

    private static byte? ParseColorChannel(string input)
    {
        if (ParseChannelToken(input) is not { } token)
        {
            return null;
        }

        var scaled = token.Scale switch
        {
            ChannelScale.Percent => (token.Value / 100d) * 255d,
            ChannelScale.FractionalNumber when token.Value <= 1d => token.Value * 255d,
            _ => token.Value
        };
        return (byte)Math.Clamp(scaled, 0d, 255d);
    }

    private static byte? ParseAlphaChannel(string input)
    {
        if (ParseChannelToken(input) is not { } token)
        {
            return null;
        }

        var scaled = token.Scale == ChannelScale.Percent
            ? (token.Value / 100d) * 255d
            : token.Value <= 1d
                ? token.Value * 255d
                : token.Value;
        return (byte)Math.Clamp(scaled, 0d, 255d);
    }
}
