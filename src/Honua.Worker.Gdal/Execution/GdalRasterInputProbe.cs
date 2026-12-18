// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Worker.Gdal.Execution;

internal readonly record struct RasterInputProbeRequest
{
    public required IGdalCommandRunner Runner { get; init; }

    public required string InputPath { get; init; }

    public required string Workspace { get; init; }

    public required GdalWorkerOptions Options { get; init; }

    public string? ExpectedETag { get; init; }

    public string ErrorPrefix { get; init; }
}

internal readonly record struct RasterInputProbeResult
{
    public JobExecutionResult? Failure { get; init; }

    public string? RawJson { get; init; }

    public GdalRasterDimensionGuard.RasterDimensions Dimensions { get; init; }

    public bool IsAdmitted => Failure is null;

    public static RasterInputProbeResult Admitted(
        string rawJson,
        GdalRasterDimensionGuard.RasterDimensions dimensions)
        => new() { RawJson = rawJson, Dimensions = dimensions };

    public static RasterInputProbeResult Rejected(JobExecutionResult failure)
        => new() { Failure = failure };
}

// Post-open raster inspection guard. Runs metadata-only `gdalinfo -json` under
// the positive raster driver allowlist (-if plus positive GDAL_SKIP and
// GDAL_PAM_ENABLED=NO) and verifies the driver, canvas size, band count, sample
// bit depth, and tile/strip block dimensions that GDAL itself reports before
// any pixel-decoding tool runs.
internal static class GdalRasterInputProbe
{
    private const string DefaultErrorPrefix = "Invalid raster input";

    public static async Task<RasterInputProbeResult> VerifyAsync(
        RasterInputProbeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.Runner);
        ArgumentNullException.ThrowIfNull(request.Options);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.InputPath);

        var prefix = string.IsNullOrWhiteSpace(request.ErrorPrefix)
            ? DefaultErrorPrefix
            : request.ErrorPrefix;

        var args = new List<string> { "-json" };
        GdalRasterInput.AddReadPin(args, request.ExpectedETag);
        args.Add(request.InputPath);

        GdalCommandResult commandResult;
        try
        {
            using var allowScope = GdalDriverAllowlistScope.AllowRasterRead(request.Options);
            using var timeoutCts = new CancellationTokenSource(request.Options.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            try
            {
                commandResult = await GdalRasterDriverAllowlist
                    .RunAsync(request.Runner, "gdalinfo", args, request.Options, request.Workspace, linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return RasterInputProbeResult.Rejected(
                    JobExecutionResult.Failed($"gdalinfo input inspection timed out after {request.Options.ToolTimeout}."));
            }
        }
        catch (InvalidOperationException ex)
        {
            return RasterInputProbeResult.Rejected(
                JobExecutionResult.InvalidInput($"{prefix}: {ex.Message}"));
        }

        if (!commandResult.Succeeded)
        {
            var detail = string.IsNullOrWhiteSpace(commandResult.StandardError)
                ? "GDAL could not open the input with the configured driver allowlist"
                : GdalErrorSanitizer.Sanitize(commandResult.StandardError, request.Workspace);
            return RasterInputProbeResult.Rejected(
                JobExecutionResult.InvalidInput($"{prefix}: unable to verify raster input with GDAL ({detail})."));
        }

        return ParseAndAdmitJson(commandResult.StandardOutput, request.Options, prefix);
    }

    public static RasterInputProbeResult ParseAndAdmitJson(
        string gdalInfoJson,
        GdalWorkerOptions options,
        string errorPrefix = DefaultErrorPrefix)
    {
        ArgumentNullException.ThrowIfNull(options);
        var prefix = string.IsNullOrWhiteSpace(errorPrefix) ? DefaultErrorPrefix : errorPrefix;

        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return FailClosed(prefix, "gdalinfo returned empty metadata for the raster input");
        }

        try
        {
            using var document = JsonDocument.Parse(gdalInfoJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return FailClosed(prefix, "gdalinfo returned malformed metadata for the raster input");
            }

            var driverError = ValidateDriver(root, options);
            if (driverError is not null)
            {
                return FailClosed(prefix, driverError);
            }

            var dims = ReadDimensions(root);
            if (dims is null)
            {
                return FailClosed(prefix, "gdalinfo did not report valid positive raster dimensions, bands, and block sizes");
            }

            if (!GdalRasterDimensionGuard.IsWithinLimits(dims.Value, options, out var limitError))
            {
                return FailClosed(prefix, limitError);
            }

            return RasterInputProbeResult.Admitted(gdalInfoJson, dims.Value);
        }
        catch (JsonException)
        {
            return FailClosed(prefix, "gdalinfo metadata output could not be parsed as JSON");
        }
    }

    private static string? ValidateDriver(JsonElement root, GdalWorkerOptions options)
    {
        if (!root.TryGetProperty("driverShortName", out var driverElement)
            || driverElement.ValueKind != JsonValueKind.String)
        {
            return "gdalinfo metadata omitted driverShortName";
        }

        var driver = driverElement.GetString()?.Trim();
        if (string.IsNullOrEmpty(driver))
        {
            return "gdalinfo metadata reported an empty driverShortName";
        }

        var allowed = GdalRasterDriverAllowlist.ResolveDrivers(options);
        if (!allowed.Contains(driver, StringComparer.OrdinalIgnoreCase))
        {
            return $"raster input opened by driver '{driver}' which is not in the configured AllowedRasterInputFormats allowlist";
        }

        return null;
    }

    private static GdalRasterDimensionGuard.RasterDimensions? ReadDimensions(JsonElement root)
    {
        var size = ReadPositivePair(root, "size");
        if (size is null)
        {
            return null;
        }

        if (!root.TryGetProperty("bands", out var bands)
            || bands.ValueKind != JsonValueKind.Array
            || bands.GetArrayLength() == 0)
        {
            return null;
        }

        var bandMetrics = ReadBandMetrics(bands);
        if (bandMetrics is null)
        {
            return null;
        }

        return new GdalRasterDimensionGuard.RasterDimensions(
            size.Value.First,
            size.Value.Second,
            bands.GetArrayLength(),
            bandMetrics.Value.MaxBitsPerSample,
            bandMetrics.Value.BlockWidth,
            bandMetrics.Value.BlockHeight);
    }

    private static (int MaxBitsPerSample, long BlockWidth, long BlockHeight)? ReadBandMetrics(JsonElement bands)
    {
        var maxBits = 0;
        var maxBlockWidth = 0L;
        var maxBlockHeight = 0L;

        foreach (var band in bands.EnumerateArray())
        {
            if (band.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var bits = ReadBandTypeBits(band);
            if (bits is null)
            {
                return null;
            }

            maxBits = Math.Max(maxBits, bits.Value);
            if (!TryAccumulateBlock(band, ref maxBlockWidth, ref maxBlockHeight))
            {
                return null;
            }
        }

        return maxBits > 0 ? (maxBits, maxBlockWidth, maxBlockHeight) : null;
    }

    private static bool TryAccumulateBlock(JsonElement band, ref long maxBlockWidth, ref long maxBlockHeight)
    {
        if (!band.TryGetProperty("block", out _))
        {
            return true;
        }

        var block = ReadPositivePair(band, "block");
        if (block is null)
        {
            return false;
        }

        maxBlockWidth = Math.Max(maxBlockWidth, block.Value.First);
        maxBlockHeight = Math.Max(maxBlockHeight, block.Value.Second);
        return true;
    }

    private static (long First, long Second)? ReadPositivePair(JsonElement container, string propertyName)
    {
        if (!container.TryGetProperty(propertyName, out var array)
            || array.ValueKind != JsonValueKind.Array
            || array.GetArrayLength() != 2)
        {
            return null;
        }

        if (!array[0].TryGetInt64(out var first) || !array[1].TryGetInt64(out var second))
        {
            return null;
        }

        return first > 0 && second > 0 ? (first, second) : null;
    }

    private static int? ReadBandTypeBits(JsonElement band)
    {
        if (!band.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return typeElement.GetString()?.Trim().ToUpperInvariant() switch
        {
            "BYTE" or "INT8" => 8,
            "UINT16" or "INT16" => 16,
            "UINT32" or "INT32" or "FLOAT32" or "CINT16" => 32,
            "UINT64" or "INT64" or "FLOAT64" or "CINT32" or "CFLOAT32" => 64,
            "CFLOAT64" => 128,
            _ => null,
        };
    }

    private static RasterInputProbeResult FailClosed(string prefix, string reason)
        => RasterInputProbeResult.Rejected(JobExecutionResult.InvalidInput($"{prefix}: {reason}"));
}
