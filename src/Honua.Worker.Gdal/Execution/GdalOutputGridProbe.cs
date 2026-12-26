// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalOutputGridProbe
{
    private const long MaxProbeVrtCharacters = 4L * 1024L * 1024L;

    internal readonly record struct ReprojectGridVerificationRequest
    {
        public required IGdalCommandRunner Runner { get; init; }
        public required GdalOutputGridGuard.ReprojectGridCheck GridCheck { get; init; }
        public required GdalOutputGridGuard.GridAdmissionDecision InitialDecision { get; init; }
        public required bool AddedAlpha { get; init; }
        public required IReadOnlyList<string> WarpArgs { get; init; }
        public required string Workspace { get; init; }
        public required string ErrorPrefix { get; init; }
    }

    internal static async Task<JobExecutionResult?> VerifyReprojectOutputGridAsync(
        ReprojectGridVerificationRequest request,
        CancellationToken cancellationToken)
    {
        var requiresProbe = request.InitialDecision.RequiresProbe;
        if (!requiresProbe && request.AddedAlpha)
        {
            var alphaDecision = GdalOutputGridGuard.EvaluateReproject(request.GridCheck with { ExtraOutputBands = 1 });
            if (!alphaDecision.IsAdmitted && !alphaDecision.RequiresProbe)
            {
                return JobExecutionResult.InvalidInput($"{request.ErrorPrefix}: {alphaDecision.Error}");
            }

            requiresProbe = alphaDecision.RequiresProbe;
        }

        return requiresProbe
            ? await VerifyWarpOutputGridAsync(
                request.Runner,
                request.WarpArgs,
                request.Workspace,
                request.GridCheck.Options,
                minBytesPerPixel: request.AddedAlpha ? 2L : 1L,
                request.ErrorPrefix,
                cancellationToken).ConfigureAwait(false)
            : null;
    }

    internal static async Task<JobExecutionResult?> VerifyWarpOutputGridAsync(
        IGdalCommandRunner runner,
        IReadOnlyList<string> warpArgs,
        string workspace,
        GdalWorkerOptions options,
        long minBytesPerPixel,
        string errorPrefix,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(warpArgs);
        ArgumentNullException.ThrowIfNull(options);

        var probePath = Path.Join(workspace, $"probe-{Guid.NewGuid():N}.vrt");
        var probeArgs = BuildVrtProbeArgs(warpArgs, probePath);

        try
        {
            using var timeoutCts = new CancellationTokenSource(options.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult probeResult;
            try
            {
                using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(options, "GTiff", "GeoJSON");
                using var vrtProbeScope = GdalVrtProbeScope.AllowForProbeOutput(probePath);
                probeResult = await GdalRasterDriverAllowlist
                    .RunAsync(runner, "gdalwarp", probeArgs, options, workspace, linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return JobExecutionResult.Failed(
                    $"gdalwarp output-grid probe timed out after {options.ToolTimeout}.");
            }

            if (!probeResult.Succeeded || !File.Exists(probePath))
            {
                var detail = string.IsNullOrWhiteSpace(probeResult.StandardError)
                    ? "output-grid VRT probe did not produce a VRT dataset"
                    : GdalErrorSanitizer.Sanitize(probeResult.StandardError, workspace);
                return JobExecutionResult.InvalidInput(
                    $"{errorPrefix}: unable to verify output grid before materialization ({detail}).");
            }

            if (!TryReadVrtDimensions(probePath, out var dims, out var parseError))
            {
                return JobExecutionResult.InvalidInput(
                    $"{errorPrefix}: unable to verify output grid before materialization ({parseError}).");
            }

            var bytesPerPixel = Math.Max(minBytesPerPixel, ComputeBytesPerPixel(dims));
            if (!GdalOutputGridGuard.TryAdmitWithFootprint(
                    dims.Width,
                    dims.Height,
                    bytesPerPixel,
                    options,
                    out var gridError))
            {
                return JobExecutionResult.InvalidInput($"{errorPrefix}: {gridError}");
            }

            RasterExecutionRecorder.Current?.ObservePlannedOutput((double)dims.Width * dims.Height);
            return null;
        }
        finally
        {
            TryDeleteFile(probePath);
        }
    }

    internal static List<string> BuildVrtProbeArgs(IReadOnlyList<string> warpArgs, string probePath)
    {
        var probeArgs = new List<string>(warpArgs.Count + 2);
        var replacedFormat = false;
        for (var i = 0; i < warpArgs.Count; i++)
        {
            if (i == warpArgs.Count - 1)
            {
                probeArgs.Add(probePath);
                break;
            }

            if (string.Equals(warpArgs[i], "-of", StringComparison.Ordinal) && i + 1 < warpArgs.Count - 1)
            {
                probeArgs.Add("-of");
                probeArgs.Add("VRT");
                replacedFormat = true;
                i++;
                continue;
            }

            probeArgs.Add(warpArgs[i]);
        }

        if (!replacedFormat)
        {
            probeArgs.Insert(0, "VRT");
            probeArgs.Insert(0, "-of");
        }

        return probeArgs;
    }

    internal static bool TryReadVrtDimensions(
        string vrtPath,
        out GdalRasterDimensionGuard.RasterDimensions dimensions,
        out string error)
    {
        dimensions = default;
        error = "";

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxProbeVrtCharacters,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };

            using var stream = File.OpenRead(vrtPath);
            using var reader = XmlReader.Create(stream, settings);

            long width = 0;
            long height = 0;
            var foundDataset = false;
            var bandCount = 0;
            var maxBitsPerSample = 0;

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (!foundDataset && string.Equals(reader.LocalName, "VRTDataset", StringComparison.Ordinal))
                {
                    foundDataset = true;
                    var widthRaw = reader.GetAttribute("rasterXSize");
                    var heightRaw = reader.GetAttribute("rasterYSize");
                    if (!long.TryParse(widthRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
                        || !long.TryParse(heightRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
                        || width <= 0
                        || height <= 0)
                    {
                        error = "VRT probe dataset declared invalid rasterXSize or rasterYSize";
                        return false;
                    }
                }
                else if (foundDataset && string.Equals(reader.LocalName, "VRTRasterBand", StringComparison.Ordinal))
                {
                    bandCount++;
                    var bits = ParseDataTypeBits(reader.GetAttribute("dataType"));
                    if (bits > maxBitsPerSample)
                    {
                        maxBitsPerSample = bits;
                    }
                }
            }

            if (!foundDataset)
            {
                error = "VRT probe output did not contain a VRTDataset element";
                return false;
            }

            dimensions = new GdalRasterDimensionGuard.RasterDimensions(
                width,
                height,
                Math.Max(1, bandCount),
                maxBitsPerSample > 0 ? maxBitsPerSample : 64);
            return true;
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            error = "VRT probe output could not be parsed";
            return false;
        }
    }

    private static int ParseDataTypeBits(string? dataType) => dataType?.Trim().ToUpperInvariant() switch
    {
        "BYTE" or "INT8" => 8,
        "UINT16" or "INT16" => 16,
        "UINT32" or "INT32" or "FLOAT32" or "CINT16" => 32,
        "UINT64" or "INT64" or "FLOAT64" or "CINT32" or "CFLOAT32" => 64,
        "CFLOAT64" => 128,
        _ => 64,
    };

    private static long ComputeBytesPerPixel(GdalRasterDimensionGuard.RasterDimensions dims)
        => dims.Bands > 0 && dims.BitsPerSample > 0
            ? checked((long)dims.Bands * ((dims.BitsPerSample + 7L) / 8L))
            : 8L;

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of per-operation scratch files.
        }
    }
}

// Scoped opt-in that omits ONLY "VRT" from GDAL_SKIP for GdalOutputGridProbe's own
// gdalwarp -of VRT probe invocation. Mirrors GdalRemoteInputScope: flows with the
// async context, verifies both tool and exact generated probe output path, and is
// restored on disposal so every normal GDAL invocation still skips VRT.
internal static class GdalVrtProbeScope
{
    private static readonly AsyncLocal<string?> ActiveProbeOutputPath = new();

    public static IDisposable AllowForProbeOutput(string probeOutputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(probeOutputPath);
        var previous = ActiveProbeOutputPath.Value;
        ActiveProbeOutputPath.Value = probeOutputPath;
        return new Restore(previous);
    }

    public static bool IsAuthorizedProbeInvocation(string tool, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var activePath = ActiveProbeOutputPath.Value;
        if (string.IsNullOrEmpty(activePath)
            || !string.Equals(tool, "gdalwarp", StringComparison.Ordinal)
            || arguments.Count < 3
            || !string.Equals(arguments[^1], activePath, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < arguments.Count - 2; i++)
        {
            if (string.Equals(arguments[i], "-of", StringComparison.Ordinal)
                && string.Equals(arguments[i + 1], "VRT", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ActiveProbeOutputPath.Value = previous;
        }
    }
}
