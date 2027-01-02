// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalNoData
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

        if (TryAppendWarpNoData(args, gdalinfoJson))
        {
            return false;
        }

        if (HasAlphaBand(gdalinfoJson))
        {
            return false;
        }

        args.Add("-dstalpha");
        return true;
    }

    // The warper clamps a nodata value the band type cannot hold, which would turn valid edge values such as 0 into nodata.
    internal static bool TryAppendWarpNoData(List<string> args, string? gdalinfoJson)
    {
        if (string.IsNullOrWhiteSpace(gdalinfoJson)
            || ParseBandNoData(gdalinfoJson) is not { } sourceNoData
            || !ReadAllBandTypes(gdalinfoJson).TrueForAll(bandType => CanHold(bandType, sourceNoData)))
        {
            return false;
        }

        args.Add("-dstnodata");
        args.Add(sourceNoData.ToString("R", CultureInfo.InvariantCulture));
        return true;
    }

    // 64-bit limits are compared after the same rounding that reading the value as a double applied.
    internal static bool CanHold(string bandType, double value) => bandType.ToUpperInvariant() switch
    {
        "BYTE" or "UINT8" => IsWholeNumberWithin(value, byte.MinValue, byte.MaxValue),
        "INT8" => IsWholeNumberWithin(value, sbyte.MinValue, sbyte.MaxValue),
        "UINT16" => IsWholeNumberWithin(value, ushort.MinValue, ushort.MaxValue),
        "INT16" => IsWholeNumberWithin(value, short.MinValue, short.MaxValue),
        "UINT32" => IsWholeNumberWithin(value, uint.MinValue, uint.MaxValue),
        "INT32" => IsWholeNumberWithin(value, int.MinValue, int.MaxValue),
        "UINT64" => IsWholeNumberWithin(value, ulong.MinValue, ulong.MaxValue),
        "INT64" => IsWholeNumberWithin(value, long.MinValue, long.MaxValue),
        "FLOAT16" => !double.IsFinite(value) || Half.IsFinite((Half)value),
        "FLOAT32" => !double.IsFinite(value) || float.IsFinite((float)value),
        _ => true,
    };

    private static bool IsWholeNumberWithin(double value, double minimum, double maximum)
        => value >= minimum && value <= maximum && double.IsInteger(value);

    public static void AppendNoDataArg(List<string> args, double? noData)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (noData is null)
        {
            return;
        }

        args.Add($"--NoDataValue={noData.Value.ToString("R", CultureInfo.InvariantCulture)}");
    }

    internal readonly record struct CalcFallbackNoDataRequest
    {
        public required IGdalCommandRunner Runner { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required string Workspace { get; init; }
        public required IReadOnlyList<string> InputPaths { get; init; }
        public string? DataType { get; init; }
    }

    internal readonly record struct CalcFallbackNoDataResult(string? Literal, string? ErrorMessage);

    internal static async Task<CalcFallbackNoDataResult> ResolveCalcFallbackNoDataAsync(
        CalcFallbackNoDataRequest request,
        CancellationToken cancellationToken)
    {
        const string script = "gdal_calc_nodata.py";
        var scriptPath = Path.Join(request.Workspace, script);
        File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", script), scriptPath, overwrite: true);
        var allowedDrivers = GdalRasterDriverAllowlist.FormatAllowedDriversOption(request.Options);
        var defaultsArgs = new List<string> { scriptPath, $"--allowed-drivers={allowedDrivers}", request.DataType ?? "Unknown" };
        defaultsArgs.AddRange(request.InputPaths);
        await GdalCommandLog.LogCommandAsync(request.Context, "python3", defaultsArgs, request.Workspace, cancellationToken).ConfigureAwait(false);
        using var defaultsTimeout = new CancellationTokenSource(request.Options.ToolTimeout);
        using var defaultsLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, defaultsTimeout.Token);
        GdalCommandResult defaults;
        try
        {
            using var defaultsScope = GdalDriverAllowlistScope.AllowRasterRead(request.Options);
            defaults = await request.Runner.RunAsync("python3", defaultsArgs, request.Workspace, defaultsLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (defaultsTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new CalcFallbackNoDataResult(null, "Output nodata detection timed out.");
        }

        var raw = defaults.StandardOutput.Trim();
        if (!defaults.Succeeded
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var fallback)
            || !double.IsFinite(fallback))
        {
            return new CalcFallbackNoDataResult(null, "Could not determine the output nodata value.");
        }

        return new CalcFallbackNoDataResult(raw, null);
    }

    internal readonly record struct CalcSourceMask(char BandLetter, double SourceNoData, string OutputNoDataLiteral);

    // gdal_calc.py masks source nodata with `==`, which never matches NaN and lets an expression turn the hole into data.
    // The sentinel is an array of its own type because a bare literal would take the narrower type of the calculation and round.
    // Also masks finite source nodata when outputDataType cannot hold it, so gdal_calc never clamps holes to valid class 0.
    internal static string WrapSourceNoDataMask(string calc, CalcSourceMask mask, string? outputDataType)
    {
        if (double.IsFinite(mask.SourceNoData))
        {
            if (outputDataType is null || CanHold(outputDataType, mask.SourceNoData))
            {
                return calc;
            }

            var sourceLiteral = FormatBareCalcLiteral(mask.SourceNoData);
            return $"where({mask.BandLetter}=={sourceLiteral},full({mask.BandLetter}.shape,{mask.OutputNoDataLiteral}),{calc})";
        }

        var maskPredicate = double.IsNaN(mask.SourceNoData)
            ? "isnan"
            : double.IsPositiveInfinity(mask.SourceNoData)
                ? "isposinf"
                : "isneginf";
        return $"where({maskPredicate}({mask.BandLetter}),full({mask.BandLetter}.shape,{mask.OutputNoDataLiteral}),{calc})";
    }
}
