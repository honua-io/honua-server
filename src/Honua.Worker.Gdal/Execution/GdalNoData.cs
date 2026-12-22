// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalNoData
{
    public const string InputName = "noData";

    public static bool TryReadExplicitNoData(
        IReadOnlyDictionary<string, string> parameters,
        out double? value,
        out string failure)
    {
        value = null;
        failure = "";

        if (!GdalJobInputReader.TryGetInput(parameters, InputName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed))
        {
            failure = $"'noData' must be a finite number; got '{raw}'";
            return false;
        }

        value = parsed;
        return true;
    }

    internal static double? ParseBandNoData(string gdalinfoJson)
    {
        if (string.IsNullOrWhiteSpace(gdalinfoJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(gdalinfoJson);
            if (!document.RootElement.TryGetProperty("bands", out var bands)
                || bands.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var band in bands.EnumerateArray())
            {
                if (band.TryGetProperty("noDataValue", out var noData)
                    && ParseNoDataElement(noData) is { } parsed)
                {
                    return parsed;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string FormatBareCalcLiteral(double value)
        => FormatCalcLiteralWithPrefix(value, string.Empty);

    internal static string FormatNumpyCalcLiteral(double value)
        => FormatCalcLiteralWithPrefix(value, "numpy.");

    private static string FormatCalcLiteralWithPrefix(double value, string prefix)
    {
        if (double.IsNaN(value))
        {
            return $"{prefix}nan";
        }

        if (double.IsPositiveInfinity(value))
        {
            return $"{prefix}inf";
        }

        if (double.IsNegativeInfinity(value))
        {
            return $"-{prefix}inf";
        }

        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static double? ParseNoDataElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDouble(out var numeric) ? numeric : null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var trimmed = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return ParseSpecialNoDataToken(trimmed)
            ?? (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null);
    }

    private static double? ParseSpecialNoDataToken(string token)
    {
        if (string.Equals(token, "NaN", StringComparison.OrdinalIgnoreCase))
        {
            return double.NaN;
        }

        if (string.Equals(token, "Infinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "+Infinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "inf", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "+inf", StringComparison.OrdinalIgnoreCase))
        {
            return double.PositiveInfinity;
        }

        if (string.Equals(token, "-Infinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "-inf", StringComparison.OrdinalIgnoreCase))
        {
            return double.NegativeInfinity;
        }

        return null;
    }

    internal static bool HasAnyBandNoData(string? gdalinfoJson)
        => AnyBand(gdalinfoJson, static band =>
            band.TryGetProperty("noDataValue", out var noData)
            && noData.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined);

    internal static bool HasAlphaBand(string? gdalinfoJson)
        => AnyBand(gdalinfoJson, static band =>
            band.TryGetProperty("colorInterpretation", out var color)
            && color.ValueKind == JsonValueKind.String
            && string.Equals(color.GetString()?.Trim(), "Alpha", StringComparison.OrdinalIgnoreCase));

    internal static string? ReadBandType(string? gdalinfoJson, int bandNumber)
    {
        if (bandNumber < 1)
        {
            return null;
        }

        string? matched = null;
        _ = AnyBand(gdalinfoJson, band =>
        {
            if (band.TryGetProperty("band", out var numberElement)
                && numberElement.TryGetInt32(out var currentBand)
                && currentBand == bandNumber
                && band.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String)
            {
                matched = typeElement.GetString()?.Trim();
                return true;
            }

            return false;
        });
        return matched;
    }

    internal static List<string> ReadAllBandTypes(string? gdalinfoJson)
    {
        var result = new List<string>();
        _ = AnyBand(gdalinfoJson, band =>
        {
            if (band.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                && typeElement.GetString()?.Trim() is { Length: > 0 } bandType)
            {
                result.Add(bandType);
            }

            return false;
        });
        return result;
    }

    private static bool AnyBand(string? gdalinfoJson, Func<JsonElement, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(gdalinfoJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(gdalinfoJson);
            if (!document.RootElement.TryGetProperty("bands", out var bands)
                || bands.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var band in bands.EnumerateArray())
            {
                if (predicate(band))
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool AppendWarpMaskArgs(List<string> args, string? gdalinfoJson)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (string.IsNullOrWhiteSpace(gdalinfoJson))
        {
            return false;
        }

        var sourceNoData = ParseBandNoData(gdalinfoJson);
        if (sourceNoData.HasValue)
        {
            args.Add("-dstnodata");
            args.Add(sourceNoData.Value.ToString("R", CultureInfo.InvariantCulture));
            return false;
        }

        if (HasAlphaBand(gdalinfoJson))
        {
            return false;
        }

        args.Add("-dstalpha");
        return true;
    }

    public static void AppendNoDataArg(List<string> args, double? noData)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (noData is null)
        {
            return;
        }

        args.Add($"--NoDataValue={noData.Value.ToString("R", CultureInfo.InvariantCulture)}");
    }
}
