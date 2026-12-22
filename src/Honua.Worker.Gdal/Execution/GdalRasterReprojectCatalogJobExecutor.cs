// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterReprojectCatalogJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterReprojectCatalogJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.reproject";

    public const string ConversionProcessId = "conversion.raster-reproject";

    private static readonly FrozenSet<string> HandledIds =
        new[] { HandledProcessId, ConversionProcessId }.ToFrozenSet(StringComparer.Ordinal);

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    // Maps the catalog's canonical resampling enum onto gdalwarp's -r flag value.
    // Mirrors ProcessPlanValidator.RasterResamplingValues so executor + validator
    // agree on the accepted set. Unknown values are rejected at the executor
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
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId, ConversionProcessId };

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
        if (processId is null || !HandledIds.Contains(processId))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing reproject inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "targetSrid", out var targetSridRaw))
        {
            return JobExecutionResult.InvalidInput("Invalid reproject inputs: missing required input 'targetSrid'.");
        }

        if (!int.TryParse(targetSridRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetSrid) || targetSrid <= 0)
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid reproject inputs: 'targetSrid' value '{targetSridRaw}' is not a positive integer.");
        }

        var resamplingFlag = "bilinear";
        if (GdalJobInputReader.TryGetInput(parameters, "resampling", out var resamplingRaw)
            && !string.IsNullOrWhiteSpace(resamplingRaw)
            && !ResamplingMap.TryGetValue(resamplingRaw.Trim(), out resamplingFlag))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid reproject inputs: 'resampling' value '{resamplingRaw}' is not in the allowed set " +
                "(nearestneighbor, bilinear, cubic, lanczos).");
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid reproject inputs: {sourceError}");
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

            var targetSrs = $"EPSG:{targetSrid.ToString(CultureInfo.InvariantCulture)}";
            var gridCheck = CreateGridCheck(sourceInput, targetSrs);
            var gridDecision = GdalOutputGridGuard.EvaluateReproject(gridCheck);
            if (!gridDecision.IsAdmitted && !gridDecision.RequiresProbe)
            {
                Log.InvalidInputs(logger, job.OperationId, gridDecision.Error);
                return JobExecutionResult.InvalidInput($"Invalid reproject inputs: {gridDecision.Error}");
            }

            var inputProbe = await new RasterProbeSession(runner, workspace, opts) { ErrorPrefix = "Invalid reproject inputs" }
                .StageAndVerifyAsync(sourceInput, inputPath, cancellationToken).ConfigureAwait(false);
            if (!inputProbe.IsAdmitted)
            {
                return inputProbe.Failure!;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdalwarp reproject", cancellationToken).ConfigureAwait(false);

            var args = new List<string>
            {
                "-overwrite",
                "-of", "GTiff",
                "-t_srs", targetSrs,
                "-r", resamplingFlag,
            };
            var addedAlpha = GdalNoData.AppendWarpMaskArgs(args, inputProbe.RawJson);
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);

            var requiresProbe = gridDecision.RequiresProbe;
            if (!requiresProbe && addedAlpha)
            {
                var alphaDecision = GdalOutputGridGuard.EvaluateReproject(gridCheck with { ExtraOutputBands = 1 });
                if (!alphaDecision.IsAdmitted && !alphaDecision.RequiresProbe)
                {
                    Log.InvalidInputs(logger, job.OperationId, alphaDecision.Error);
                    return JobExecutionResult.InvalidInput($"Invalid reproject inputs: {alphaDecision.Error}");
                }

                requiresProbe = alphaDecision.RequiresProbe;
            }

            if (requiresProbe)
            {
                var probeFailure = await GdalOutputGridProbe.VerifyWarpOutputGridAsync(
                    runner,
                    args,
                    workspace,
                    opts,
                    minBytesPerPixel: addedAlpha ? 2L : 1L,
                    "Invalid reproject inputs",
                    cancellationToken).ConfigureAwait(false);
                if (probeFailure is not null)
                {
                    Log.InvalidInputs(logger, job.OperationId, probeFailure.ErrorMessage ?? gridDecision.Error);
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
            await context.ReportProgressAsync(80, "Encoding reprojected raster artifact", cancellationToken).ConfigureAwait(false);

            var outputLength = new FileInfo(outputPath).Length;
            if (outputLength == 0)
            {
                return JobExecutionResult.Failed("gdalwarp produced an empty output raster.");
            }

            var publishError = await GdalArtifactPublisher.PublishFileAsync(
                context, opts, logger, job.OperationId, outputPath, GeoTiffContentType,
                "Reprojected raster", cancellationToken).ConfigureAwait(false);
            if (publishError is not null)
            {
                return JobExecutionResult.Failed(publishError);
            }

            await context.ReportProgressAsync(100, "Reproject completed", cancellationToken).ConfigureAwait(false);

            Log.ReprojectCompleted(logger, job.OperationId, targetSrid, outputLength);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private GdalOutputGridGuard.ReprojectGridCheck CreateGridCheck(
        GdalRasterInput sourceInput,
        string targetSrs)
        => new()
        {
            Source = sourceInput,
            TargetSrs = targetSrs,
            Options = options.CurrentValue,
        };

    private static partial class Log
    {
        [LoggerMessage(9270, LogLevel.Warning,
            "GDAL raster reproject (catalog) executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9271, LogLevel.Warning,
            "GDAL raster reproject (catalog) executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9272, LogLevel.Error,
            "GDAL raster reproject (catalog) executor failed job {OperationId}: gdalwarp exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9273, LogLevel.Error,
            "GDAL raster reproject (catalog) executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9275, LogLevel.Information,
            "GDAL raster reproject (catalog) executor completed job {OperationId}: targetSrid={TargetSrid}, bytes={Bytes}")]
        public static partial void ReprojectCompleted(ILogger logger, string operationId, int targetSrid, long bytes);
    }
}
