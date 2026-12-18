// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterResampleJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterResampleJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.resample";

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    // Maps the catalog's canonical resampling enum onto gdalwarp's -r flag value.
    // Mirrors ProcessPlanValidator.RasterResamplingValues so executor + validator
    // agree on the accepted set; unknown values are rejected at the executor
    // boundary to defend against bypassed validation.
    private static readonly FrozenDictionary<string, string> ResamplingMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["nearestneighbor"] = "near",
            ["nearest-neighbor"] = "near",
            ["nearest"] = "near",
            ["bilinear"] = "bilinear",
            ["cubic"] = "cubic",
            ["bicubic"] = "cubic",
            ["lanczos"] = "lanczos",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public IReadOnlySet<string> AcceptedRuntimeProfiles => NativeProfileSet;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var parameters = job.Spec.Parameters;
        var processId = GdalJobInputReader.ResolveProcessId(parameters);
        if (!string.Equals(processId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing resample inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!TryReadPositiveDouble(parameters, "cellSize", out var cellSizeX, out var cellError))
        {
            return JobExecutionResult.InvalidInput($"Invalid resample inputs: {cellError}");
        }

        var cellSizeY = cellSizeX;
        if (GdalJobInputReader.TryGetInput(parameters, "cellSizeY", out var cellSizeYRaw)
            && !string.IsNullOrWhiteSpace(cellSizeYRaw)
            && !TryReadPositiveDouble(parameters, "cellSizeY", out cellSizeY, out var cellYError))
        {
            return JobExecutionResult.InvalidInput($"Invalid resample inputs: {cellYError}");
        }

        var resamplingFlag = "bilinear";
        if (GdalJobInputReader.TryGetInput(parameters, "resampling", out var resamplingRaw)
            && !string.IsNullOrWhiteSpace(resamplingRaw)
            && !ResamplingMap.TryGetValue(resamplingRaw.Trim(), out resamplingFlag))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid resample inputs: 'resampling' value '{resamplingRaw}' is not in the allowed set " +
                "(nearestneighbor, bilinear, cubic, lanczos).");
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid resample inputs: {sourceError}");
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Both second segments are fixed relative literal filenames, so they can
            // never be rooted and silently discard workspace.
            var inputPath = sourceInput.ReferencedPath ?? Path.Join(workspace, "input.tif");
            using var remoteInputScope = GdalRemoteInputScope.Trust(sourceInput.ReferencedPath);
            var outputPath = Path.Join(workspace, "output.tif");
            // Bound the DECLARED pixel footprint before invoking GDAL so a
            // compressible GeoTIFF declaring enormous dimensions cannot force a
            // decompression-bomb allocation.
            if (!sourceInput.TryAdmit(opts, out var dimensionError))
            {
                return JobExecutionResult.InvalidInput($"Invalid raster input: {dimensionError}");
            }

            // Bound the caller-controlled OUTPUT resolution (-tr) before gdalwarp derives
            // the output grid from the input extent ÷ target cell size. When bounds are
            // analytically readable (including sheared ModelTransformationTag), bound
            // against the transformed bounding-box extent. When dimensions or non-affine
            // georeferencing (GCPs, RPCs, or non-TIFF/PNG/JPEG formats) cannot be verified
            // analytically, verify the real gdalwarp -of VRT grid before materializing.
            if (!TryGetInputGrid(
                    sourceInput,
                    out var inputDims,
                    out var extentX,
                    out var extentY,
                    out var requiresProbe,
                    out var gridError))
            {
                return JobExecutionResult.InvalidInput($"Invalid resample inputs: {gridError}");
            }

            var bytesPerPixel = inputDims.Bands > 0 && inputDims.BitsPerSample > 0
                ? checked((long)inputDims.Bands * ((inputDims.BitsPerSample + 7L) / 8L))
                : 8L;

            if (!requiresProbe
                && !GdalOutputGridGuard.TryAdmitResolutionWithFootprint(
                    extentX,
                    extentY,
                    cellSizeX,
                    cellSizeY,
                    bytesPerPixel,
                    opts,
                    out var resolutionError))
            {
                return JobExecutionResult.InvalidInput($"Invalid resample inputs: {resolutionError}");
            }

            if (sourceInput.InlineBytes is { } inlineBytes)
            {
                await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
            }

            var inputProbe = await GdalRasterInputProbe.VerifyAsync(
                new RasterInputProbeRequest
                {
                    Runner = runner,
                    InputPath = inputPath,
                    Workspace = workspace,
                    Options = opts,
                    ExpectedETag = sourceInput.ExpectedETag,
                    ErrorPrefix = "Invalid resample inputs",
                },
                cancellationToken).ConfigureAwait(false);
            if (!inputProbe.IsAdmitted)
            {
                return inputProbe.Failure!;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdalwarp resample", cancellationToken).ConfigureAwait(false);

            var args = new List<string>
            {
                "-overwrite",
                "-of", "GTiff",
                "-tr", FormatDouble(cellSizeX), FormatDouble(cellSizeY),
                "-r", resamplingFlag,
            };
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);

            if (requiresProbe)
            {
                var probeFailure = await GdalOutputGridProbe.VerifyWarpOutputGridAsync(
                    runner,
                    args,
                    workspace,
                    opts,
                    minBytesPerPixel: bytesPerPixel,
                    "Invalid resample inputs",
                    cancellationToken).ConfigureAwait(false);
                if (probeFailure is not null)
                {
                    Log.InvalidInputs(logger, job.OperationId, probeFailure.ErrorMessage ?? "output grid probe failed");
                    return probeFailure;
                }
            }

            await GdalCommandLog.LogCommandAsync(context, "gdalwarp", args, workspace, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult result;
            try
            {
                using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
                result = await GdalRasterDriverAllowlist.RunAsync(runner, "gdalwarp", args, opts, workspace, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.ToolTimedOut(logger, job.OperationId, opts.ToolTimeout);
                return JobExecutionResult.Failed($"gdalwarp timed out after {opts.ToolTimeout}.");
            }

            if (!result.Succeeded)
            {
                Log.ToolFailed(logger, job.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
                return JobExecutionResult.Failed(
                    $"gdalwarp exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, workspace)}");
            }

            if (!File.Exists(outputPath))
            {
                return JobExecutionResult.Failed("gdalwarp reported success but produced no output raster.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "Encoding resampled raster artifact", cancellationToken).ConfigureAwait(false);

            var outputLength = new FileInfo(outputPath).Length;
            if (outputLength == 0)
            {
                return JobExecutionResult.Failed("gdalwarp produced an empty output raster.");
            }

            var publishError = await GdalArtifactPublisher.PublishFileAsync(
                context, opts, logger, job.OperationId, outputPath, GeoTiffContentType,
                "Resampled raster", cancellationToken).ConfigureAwait(false);
            if (publishError is not null)
            {
                return JobExecutionResult.Failed(publishError);
            }

            await context.ReportProgressAsync(100, "Resample completed", cancellationToken).ConfigureAwait(false);

            Log.ResampleCompleted(logger, job.OperationId, cellSizeX, outputLength);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static bool TryReadPositiveDouble(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        out double value,
        out string failure)
    {
        value = 0d;
        failure = "";

        if (!GdalJobInputReader.TryGetInput(parameters, name, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            failure = $"missing required input '{name}'";
            return false;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed)
            || double.IsInfinity(parsed)
            || parsed <= 0d)
        {
            failure = $"{name} must be a positive finite number; got '{raw}'";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryGetInputGrid(
        GdalRasterInput sourceInput,
        out GdalRasterDimensionGuard.RasterDimensions dimensions,
        out double extentX,
        out double extentY,
        out bool requiresProbe,
        out string error)
    {
        dimensions = default;
        extentX = 0d;
        extentY = 0d;
        requiresProbe = false;
        error = "";

        if (sourceInput.InlineBytes is { } inlineBytes)
        {
            if (!GdalRasterDimensionGuard.TryReadRasterDimensions(inlineBytes, out dimensions))
            {
                requiresProbe = true;
                return true;
            }

            var bounds = GdalGeoTiffBoundsReader.ReadBounds(inlineBytes, dimensions);
            if (bounds is not null)
            {
                extentX = bounds.MaxX - bounds.MinX;
                extentY = bounds.MaxY - bounds.MinY;
                if (!double.IsFinite(extentX) || !double.IsFinite(extentY) || extentX <= 0d || extentY <= 0d)
                {
                    requiresProbe = true;
                }

                return true;
            }

            if (GdalGeoTiffBoundsGeometry.HasUnresolvedWarpGeoreferencing(inlineBytes))
            {
                requiresProbe = true;
                return true;
            }

            GdalRasterDimensionGuard.ReadGeoTiffPixelScale(inlineBytes, out var scaleX, out var scaleY);
            extentX = dimensions.Width * scaleX;
            extentY = dimensions.Height * scaleY;
            if (!double.IsFinite(extentX) || !double.IsFinite(extentY) || extentX <= 0d || extentY <= 0d)
            {
                requiresProbe = true;
            }

            return true;
        }

        if (sourceInput.DeclaredDimensions is not { } declaredDimensions)
        {
            error = "referenced raster is missing bounded catalog dimensions";
            return false;
        }

        if (sourceInput.DeclaredPixelScale is not { } declaredPixelScale)
        {
            error = "referenced raster is missing catalog-probed pixel scale for output-grid admission";
            return false;
        }

        dimensions = new GdalRasterDimensionGuard.RasterDimensions(
            declaredDimensions.Width,
            declaredDimensions.Height,
            declaredDimensions.BandCount,
            declaredDimensions.BitsPerSample);
        extentX = declaredDimensions.Width * declaredPixelScale.X;
        extentY = declaredDimensions.Height * declaredPixelScale.Y;
        return true;
    }

    private static string FormatDouble(double value)
        => value.ToString("R", CultureInfo.InvariantCulture);

    private static partial class Log
    {
        [LoggerMessage(9310, LogLevel.Warning,
            "GDAL raster resample executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9311, LogLevel.Warning,
            "GDAL raster resample executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9312, LogLevel.Error,
            "GDAL raster resample executor failed job {OperationId}: gdalwarp exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9313, LogLevel.Error,
            "GDAL raster resample executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9315, LogLevel.Information,
            "GDAL raster resample executor completed job {OperationId}: cellSize={CellSize}, bytes={Bytes}")]
        public static partial void ResampleCompleted(ILogger logger, string operationId, double cellSize, long bytes);
    }
}
