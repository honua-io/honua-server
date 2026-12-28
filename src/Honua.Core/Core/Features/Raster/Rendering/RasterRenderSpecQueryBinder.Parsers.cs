// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public static partial class RasterRenderSpecQueryBinder
{
    private static ParseValue<IReadOnlyList<RasterRescaleRange>?> ParseRescale(IReadOnlyList<string> raw)
    {
        if (raw.Count == 0)
        {
            return ParseValue<IReadOnlyList<RasterRescaleRange>?>.Ok(null);
        }

        if (raw.Count > RasterRenderSpec.MaxRescaleEntries)
        {
            return ParseValue<IReadOnlyList<RasterRescaleRange>?>.Fail(
                RasterRenderErrorCodes.UnsupportedParameter,
                $"Parameter 'rescale' supports at most {RasterRenderSpec.MaxRescaleEntries} entries.",
                ["rescale"]);
        }

        var list = new RasterRescaleRange[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var parts = raw[i].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var min) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var max) ||
                !double.IsFinite(min) || !double.IsFinite(max))
            {
                return ParseValue<IReadOnlyList<RasterRescaleRange>?>.Fail(
                    RasterRenderErrorCodes.InvalidParameter,
                    $"Invalid rescale range '{raw[i]}'.",
                    ["rescale"]);
            }

            list[i] = new RasterRescaleRange(min, max);
        }

        return ParseValue<IReadOnlyList<RasterRescaleRange>?>.Ok(list);
    }

    private static ParseValue<ParsedColormap> ParseColormap(string? raw)
    {
        if (raw is null)
        {
            return ParseValue<ParsedColormap>.Ok(default);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return ParseValue<ParsedColormap>.Ok(ParseColormapRoot(doc.RootElement));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return ParseValue<ParsedColormap>.Fail(RasterRenderErrorCodes.InvalidParameter, "Invalid inline colormap JSON.", ["colormap"]);
        }
    }

    private static ParsedColormap ParseColormapRoot(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            var points = new List<RasterColormapEntry>();
            foreach (var prop in root.EnumerateObject())
            {
                if (!double.TryParse(prop.Name, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value))
                {
                    throw new FormatException("Colormap key must be a finite number.");
                }

                points.Add(ReadRgba(value, prop.Value));
            }

            return points.Count > 0
                ? new ParsedColormap(new RasterColormap { Entries = points }, null)
                : throw new FormatException("Colormap must define at least one colour.");
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            var intervals = new List<RasterColormapInterval>();
            foreach (var item in root.EnumerateArray())
            {
                intervals.Add(ReadInterval(item));
            }

            return intervals.Count > 0
                ? new ParsedColormap(null, intervals)
                : throw new FormatException("Colormap must define at least one colour.");
        }

        throw new FormatException("Unsupported colormap JSON shape.");
    }

    private static RasterColormapInterval ReadInterval(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2 ||
            item[0].ValueKind != JsonValueKind.Array || item[0].GetArrayLength() != 2)
        {
            throw new FormatException("Colormap interval entry must be [[min, max], [r, g, b, a]].");
        }

        if (!item[0][0].TryGetDouble(out var min) || !double.IsFinite(min) ||
            !item[0][1].TryGetDouble(out var max) || !double.IsFinite(max) || max < min)
        {
            throw new FormatException("Colormap interval bounds must be finite with max >= min.");
        }

        var color = ReadRgba(min, item[1]);
        return new RasterColormapInterval
        {
            Min = min,
            Max = max,
            Red = color.Red,
            Green = color.Green,
            Blue = color.Blue,
            Alpha = color.Alpha
        };
    }

    private static RasterColormapEntry ReadRgba(double value, JsonElement rgba)
    {
        if (rgba.ValueKind != JsonValueKind.Array || rgba.GetArrayLength() is < 3 or > 4)
        {
            throw new FormatException("Colormap entry must be an RGB or RGBA array.");
        }

        var alpha = rgba.GetArrayLength() == 4 ? rgba[3].GetByte() : (byte)255;
        return new RasterColormapEntry(value, rgba[0].GetByte(), rgba[1].GetByte(), rgba[2].GetByte(), alpha);
    }

    private static ParseValue<double?> ParseNoData(string? raw)
    {
        if (raw is null)
        {
            return ParseValue<double?>.Ok(null);
        }

        if (string.Equals(raw.Trim(), "nan", StringComparison.OrdinalIgnoreCase))
        {
            return ParseValue<double?>.Ok(double.NaN);
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? ParseValue<double?>.Ok(value)
            : ParseValue<double?>.Fail(RasterRenderErrorCodes.InvalidParameter, $"Invalid nodata value '{raw}'.", ["nodata"]);
    }

    private static ParseValue<RasterResampling> ParseResampling(string? raw)
    {
        if (raw is null)
        {
            return ParseValue<RasterResampling>.Ok(RasterResampling.Nearest);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "nearest" => ParseValue<RasterResampling>.Ok(RasterResampling.Nearest),
            "bilinear" => ParseValue<RasterResampling>.Ok(RasterResampling.Bilinear),
            _ => ParseValue<RasterResampling>.Fail(RasterRenderErrorCodes.InvalidParameter, $"Invalid resampling value '{raw}'.", ["resampling"]),
        };
    }

    private static ParseValue<bool> ParseReturnMask(IReadOnlyList<string> raw)
    {
        if (raw.Count == 0)
        {
            return ParseValue<bool>.Ok(true);
        }

        return bool.TryParse(raw[0].Trim(), out var parsed)
            ? ParseValue<bool>.Ok(parsed)
            : ParseValue<bool>.Fail(RasterRenderErrorCodes.InvalidParameter, $"Invalid returnMask value '{raw[0]}'.", ["returnMask"]);
    }

    private static ParseValue<JsonElement?> ParseAlgorithmParams(IReadOnlyList<string> raw)
    {
        if (raw.Count == 0)
        {
            return ParseValue<JsonElement?>.Ok(null);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw[0]);

            // Text that is not valid Unicode parses, and fails only when it is read for the hash.
            _ = RasterRenderSpec.CanonicalizeJson(doc.RootElement);
            return ParseValue<JsonElement?>.Ok(doc.RootElement.Clone());
        }
        catch (Exception unreadable) when (unreadable is JsonException or InvalidOperationException)
        {
            return ParseValue<JsonElement?>.Fail(RasterRenderErrorCodes.InvalidParameter, "Invalid algorithmParams JSON.", ["algorithmParams"]);
        }
    }

    private static ParseValue<RasterOutputFormat> ParseFormat(string? raw)
    {
        if (raw is null)
        {
            return ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Png);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "png" => ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Png),
            "jpeg" => ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Jpeg),
            "webp" => ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Webp),
            "tif" => ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Tif),
            "npy" => ParseValue<RasterOutputFormat>.Ok(RasterOutputFormat.Npy),
            _ => ParseValue<RasterOutputFormat>.Fail(RasterRenderErrorCodes.InvalidParameter, $"Invalid format value '{raw}'.", ["format"]),
        };
    }
}
