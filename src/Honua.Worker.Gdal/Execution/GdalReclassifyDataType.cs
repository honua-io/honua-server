// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Worker.Gdal.Execution;

// Widens the output data type of raster.reclassify when no explicit dataType was given
// and a remap or default output value would overflow or lose precision in the source band type.
internal static class GdalReclassifyDataType
{
    private static readonly string[] Candidates =
    [
        "Byte",
        "UInt16",
        "Int16",
        "UInt32",
        "Int32",
        "Float32",
        "Float64",
    ];

    public static string? Resolve(string? probeJson, (string Remap, IReadOnlyDictionary<string, string> Parameters) inputs)
    {
        var sourceType = GdalNoData.ReadBandType(probeJson, 1);
        if (string.IsNullOrWhiteSpace(sourceType))
        {
            return null;
        }

        var (values, hasDefaultValue) = ReadOutputValues(inputs.Remap, inputs.Parameters);
        if (values.Count == 0 || CanHoldAll(sourceType, values))
        {
            return null;
        }

        var preserveFloatingPoint = !hasDefaultValue && IsFloatingPoint(sourceType);
        var requiredSourceBounds = hasDefaultValue ? null : TypeBounds(sourceType);
        foreach (var candidate in Candidates)
        {
            if (preserveFloatingPoint && !IsFloatingPoint(candidate))
            {
                continue;
            }

            if (requiredSourceBounds is { } bounds
                && (!CanHoldValue(candidate, bounds.Min) || !CanHoldValue(candidate, bounds.Max)))
            {
                continue;
            }

            if (CanHoldAll(candidate, values))
            {
                return candidate;
            }
        }

        return "Float64";
    }

    private static (List<double> Values, bool HasDefaultValue) ReadOutputValues(
        string remap,
        IReadOnlyDictionary<string, string> parameters)
    {
        var values = new List<double>();
        var hasDefault = false;
        if (GdalJobInputReader.TryGetInput(parameters, "defaultValue", out var defaultRaw)
            && !string.IsNullOrWhiteSpace(defaultRaw)
            && double.TryParse(defaultRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var defaultValue)
            && double.IsFinite(defaultValue))
        {
            hasDefault = true;
            values.Add(defaultValue);
        }

        var entries = remap.Split(
            GdalRasterReclassifyJobExecutor.EntrySeparator,
            GdalRasterReclassifyJobExecutor.MaxRemapEntries,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon >= entry.Length - 1)
            {
                continue;
            }

            var valuePart = entry[(colon + 1)..].Trim();
            if (double.TryParse(valuePart, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed))
            {
                values.Add(parsed);
            }
        }

        return (values, hasDefault);
    }

    private static bool CanHoldAll(string bandType, List<double> values)
    {
        foreach (var value in values)
        {
            if (!CanHoldValue(bandType, value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanHoldValue(string bandType, double value) => bandType.ToUpperInvariant() switch
    {
        "BYTE" or "UINT8" => IsWholeInRange(value, byte.MinValue, byte.MaxValue),
        "INT8" => IsWholeInRange(value, sbyte.MinValue, sbyte.MaxValue),
        "UINT16" => IsWholeInRange(value, ushort.MinValue, ushort.MaxValue),
        "INT16" => IsWholeInRange(value, short.MinValue, short.MaxValue),
        "UINT32" => IsWholeInRange(value, uint.MinValue, uint.MaxValue),
        "INT32" => IsWholeInRange(value, int.MinValue, int.MaxValue),
        "FLOAT32" => FitsFloat32(value),
        "FLOAT64" => double.IsFinite(value),
        _ => true,
    };

    private static bool IsWholeInRange(double value, double min, double max)
        => double.IsInteger(value) && value >= min && value <= max;

    private static bool FitsFloat32(double value)
    {
        if (!double.IsFinite(value))
        {
            return false;
        }

        var narrowed = (float)value;
        return float.IsFinite(narrowed)
            && BitConverter.DoubleToInt64Bits(narrowed) == BitConverter.DoubleToInt64Bits(value);
    }

    private static bool IsFloatingPoint(string bandType)
        => bandType.ToUpperInvariant() is "FLOAT16" or "FLOAT32" or "FLOAT64";

    private static (double Min, double Max)? TypeBounds(string bandType) => bandType.ToUpperInvariant() switch
    {
        "BYTE" or "UINT8" => (byte.MinValue, byte.MaxValue),
        "INT8" => (sbyte.MinValue, sbyte.MaxValue),
        "UINT16" => (ushort.MinValue, ushort.MaxValue),
        "INT16" => (short.MinValue, short.MaxValue),
        "UINT32" => (uint.MinValue, uint.MaxValue),
        "INT32" => (int.MinValue, int.MaxValue),
        _ => null,
    };
}
