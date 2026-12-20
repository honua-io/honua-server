// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public static partial class RasterRenderSpecQueryBinder
{
    private static bool TryParseRescale(IReadOnlyList<string> raw, out IReadOnlyList<RasterRescaleRange>? rescale, out RasterRenderSpecBindError? error)
    {
        rescale = null;
        error = null;
        if (raw.Count == 0)
        {
            return true;
        }

        if (raw.Count > RasterRenderSpec.MaxRescaleEntries)
        {
            error = new("unsupported_parameter", $"Parameter 'rescale' supports at most {RasterRenderSpec.MaxRescaleEntries} entries.");
            return false;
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
                error = new("invalid_parameter", $"Invalid rescale range '{raw[i]}'.");
                return false;
            }

            list[i] = new RasterRescaleRange(min, max);
        }

        rescale = list;
        return true;
    }

    private static bool TryParseColormap(string? raw, out RasterColormap? colormap, out RasterRenderSpecBindError? error)
    {
        colormap = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            colormap = new RasterColormap { Entries = ParseColormapEntries(doc.RootElement) };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            error = new("invalid_parameter", "Invalid inline colormap JSON.");
            return false;
        }
    }

    private static List<RasterColormapEntry> ParseColormapEntries(JsonElement root)
    {
        var entries = new List<RasterColormapEntry>();
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (!double.TryParse(prop.Name, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value))
                {
                    throw new FormatException("Colormap key must be a finite number.");
                }

                entries.Add(ReadRgba(value, prop.Value));
            }

            return entries;
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2 ||
                    item[0].ValueKind != JsonValueKind.Array || item[0].GetArrayLength() is < 1 or > 2)
                {
                    throw new FormatException("Colormap interval entry must be [[min, max], [r, g, b, a]].");
                }

                if (!item[0][0].TryGetDouble(out var minValue) || !double.IsFinite(minValue))
                {
                    throw new FormatException("Colormap interval value must be a finite number.");
                }

                entries.Add(ReadRgba(minValue, item[1]));
            }

            return entries;
        }

        throw new FormatException("Unsupported colormap JSON shape.");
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

    private static bool TryParseNoData(string? raw, out double? noData, out RasterRenderSpecBindError? error)
    {
        noData = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (string.Equals(raw.Trim(), "nan", StringComparison.OrdinalIgnoreCase))
        {
            noData = double.NaN;
            return true;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            error = new("invalid_parameter", $"Invalid nodata value '{raw}'.");
            return false;
        }

        noData = value;
        return true;
    }

    private static bool TryParseResampling(string? raw, out RasterResampling resampling, out RasterRenderSpecBindError? error)
    {
        resampling = RasterResampling.Nearest;
        error = null;
        if (raw is null)
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "nearest":
                resampling = RasterResampling.Nearest;
                return true;
            case "bilinear":
                resampling = RasterResampling.Bilinear;
                return true;
            default:
                error = new("invalid_parameter", $"Invalid resampling value '{raw}'.");
                return false;
        }
    }

    private static bool TryParseReturnMask(IReadOnlyList<string> raw, out bool returnMask, out RasterRenderSpecBindError? error)
    {
        returnMask = true;
        error = null;
        if (raw.Count == 0)
        {
            return true;
        }

        if (!bool.TryParse(raw[0].Trim(), out returnMask))
        {
            error = new("invalid_parameter", $"Invalid returnMask value '{raw[0]}'.");
            return false;
        }

        return true;
    }

    private static bool TryParseAlgorithmParams(IReadOnlyList<string> raw, out JsonElement? parsed, out RasterRenderSpecBindError? error)
    {
        parsed = null;
        error = null;
        if (raw.Count == 0)
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw[0]);
            parsed = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            error = new("invalid_parameter", "Invalid algorithmParams JSON.");
            return false;
        }
    }

    private static bool TryParseFormat(string? raw, out RasterOutputFormat format, out RasterRenderSpecBindError? error)
    {
        format = RasterOutputFormat.Png;
        error = null;
        if (raw is null)
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "png":
                format = RasterOutputFormat.Png;
                return true;
            case "jpeg":
                format = RasterOutputFormat.Jpeg;
                return true;
            case "webp":
                format = RasterOutputFormat.Webp;
                return true;
            case "tif":
                format = RasterOutputFormat.Tif;
                return true;
            case "npy":
                format = RasterOutputFormat.Npy;
                return true;
            default:
                error = new("invalid_parameter", $"Invalid format value '{raw}'.");
                return false;
        }
    }
}
