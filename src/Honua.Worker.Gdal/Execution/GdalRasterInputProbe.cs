// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Worker.Gdal.Execution;

internal readonly record struct RasterProbeSession(
    IGdalCommandRunner Runner,
    string Workspace,
    GdalWorkerOptions Options)
{
    public string ErrorPrefix { get; init; }

    public Task<RasterInputProbeResult> VerifyPathAsync(
        string inputPath,
        string? expectedETag,
        CancellationToken cancellationToken)
        => GdalRasterInputProbe.VerifyAsync(
            new RasterInputProbeRequest
            {
                Runner = Runner,
                InputPath = inputPath,
                Workspace = Workspace,
                Options = Options,
                ExpectedETag = expectedETag,
                ErrorPrefix = ErrorPrefix,
            },
            cancellationToken);

    public async Task<RasterInputProbeResult> StageAndVerifyAsync(
        GdalRasterInput source,
        string inputPath,
        CancellationToken cancellationToken)
    {
        if (source.InlineBytes is { } inlineBytes)
        {
            await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
        }

        return await VerifyPathAsync(inputPath, source.ExpectedETag, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterInputProbeResult> StageAndVerifyAsync(
        byte[] inlineBytes,
        string inputPath,
        CancellationToken cancellationToken)
    {
        await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
        return await VerifyPathAsync(inputPath, expectedETag: null, cancellationToken).ConfigureAwait(false);
    }
}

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

        var prefix = NormalizePrefix(request.ErrorPrefix);
        var (commandResult, failure) = await RunGdalInfoAsync(request, prefix, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return RasterInputProbeResult.Rejected(failure);
        }

        if (!commandResult!.Succeeded)
        {
            var detail = string.IsNullOrWhiteSpace(commandResult.StandardError)
                ? "GDAL could not open the input with the configured driver allowlist"
                : GdalErrorSanitizer.Sanitize(commandResult.StandardError, request.Workspace);
            var isTransientRemote = GdalRemoteInputScope.Classify([request.InputPath]).Remote
                && IsTransientRemoteError(commandResult.StandardError);
            var message = $"{prefix}: unable to verify raster input with GDAL ({detail}).";
            return RasterInputProbeResult.Rejected(
                isTransientRemote ? JobExecutionResult.Failed(message) : JobExecutionResult.InvalidInput(message));
        }

        return AdmitOpenedInput(
            request.InputPath, ParseAndAdmitJson(commandResult.StandardOutput, request.Options, prefix));
    }

    public static RasterInputProbeResult AdmitOpenedInput(string inputPath, RasterInputProbeResult admission)
    {
        if (admission.IsAdmitted)
        {
            RasterExecutionRecorder.Current?.ObserveOpenedInput(inputPath, admission.Dimensions);
        }

        return admission;
    }

    public static RasterInputProbeResult ParseAndAdmitJson(
        string gdalInfoJson,
        GdalWorkerOptions options,
        string errorPrefix = DefaultErrorPrefix)
    {
        ArgumentNullException.ThrowIfNull(options);
        var prefix = NormalizePrefix(errorPrefix);

        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return FailClosed(prefix, "gdalinfo returned empty metadata for the raster input");
        }

        try
        {
            return AdmitDocument(gdalInfoJson, options, prefix);
        }
        catch (JsonException)
        {
            return FailClosed(prefix, "gdalinfo metadata output could not be parsed as JSON");
        }
    }

    private static async Task<(GdalCommandResult? Result, JobExecutionResult? Failure)> RunGdalInfoAsync(
        RasterInputProbeRequest request,
        string prefix,
        CancellationToken cancellationToken)
    {
        var args = new List<string> { "-json" };
        GdalRasterInput.AddReadPin(args, request.ExpectedETag);
        args.Add(request.InputPath);

        try
        {
            using var allowScope = GdalDriverAllowlistScope.AllowRasterRead(request.Options);
            using var timeoutCts = new CancellationTokenSource(request.Options.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            try
            {
                var result = await GdalRasterDriverAllowlist
                    .RunAsync(request.Runner, "gdalinfo", args, request.Options, request.Workspace, linked.Token)
                    .ConfigureAwait(false);
                return (result, null);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return (null, JobExecutionResult.Failed($"gdalinfo input inspection timed out after {request.Options.ToolTimeout}."));
            }
        }
        catch (InvalidOperationException)
        {
            return (null, JobExecutionResult.InvalidInput(
                $"{prefix}: unable to verify raster input because the raster driver allowlist configuration is invalid."));
        }
    }

    private static RasterInputProbeResult AdmitDocument(
        string rawJson,
        GdalWorkerOptions options,
        string prefix)
    {
        using var document = JsonDocument.Parse(rawJson);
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

        return RasterInputProbeResult.Admitted(rawJson, dims.Value);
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
            bandMetrics.Value.MaxBitsPerSample)
        {
            BlockWidth = bandMetrics.Value.BlockWidth,
            BlockHeight = bandMetrics.Value.BlockHeight,
        };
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

            var block = ReadBandBlock(band);
            if (block is null)
            {
                return null;
            }

            maxBits = Math.Max(maxBits, bits.Value);
            maxBlockWidth = Math.Max(maxBlockWidth, block.Value.Width);
            maxBlockHeight = Math.Max(maxBlockHeight, block.Value.Height);
        }

        return maxBits > 0 ? (maxBits, maxBlockWidth, maxBlockHeight) : null;
    }

    private static (long Width, long Height)? ReadBandBlock(JsonElement band)
    {
        if (!band.TryGetProperty("block", out _))
        {
            return (0L, 0L);
        }

        var block = ReadPositivePair(band, "block");
        return block is null ? null : (block.Value.First, block.Value.Second);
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

    private static readonly string[] TransientRemoteMarkers =
    [
        "timed out",
        "timeout",
        "connection reset",
        "connection refused",
        "connection closed",
        "temporarily unavailable",
        "temporary failure",
        "service unavailable",
        "could not resolve host",
        "failed to connect",
        "recv failure",
        "ssl connect error",
        "slow down",
        "throttl",
        "try again",
        "internalerror",
        "requesttimeout",
        "http response code: 408",
        "http response code: 429",
        "http response code: 500",
        "http response code: 502",
        "http response code: 503",
        "http response code: 504",
    ];

    internal static bool IsTransientRemoteError(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        foreach (var marker in TransientRemoteMarkers)
        {
            if (stderr.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePrefix(string? errorPrefix)
        => string.IsNullOrWhiteSpace(errorPrefix) ? DefaultErrorPrefix : errorPrefix;

    private static RasterInputProbeResult FailClosed(string prefix, string reason)
        => RasterInputProbeResult.Rejected(JobExecutionResult.InvalidInput($"{prefix}: {reason}"));
}
