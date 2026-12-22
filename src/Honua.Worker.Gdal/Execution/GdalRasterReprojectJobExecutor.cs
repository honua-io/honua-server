// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterReprojectJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterReprojectJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "gdal.gdalwarp";

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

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
        await context.ReportProgressAsync(5, "Parsing reprojection inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "targetSrs", out var targetSrs))
        {
            return JobExecutionResult.InvalidInput("Invalid reprojection inputs: missing required input 'targetSrs'.");
        }

        if (!GdalSrsToken.IsValid(targetSrs))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid reprojection inputs: 'targetSrs' value '{targetSrs}' is not an accepted CRS token " +
                "(expected an EPSG code like 'EPSG:3857' or a positive integer).");
        }

        GdalJobInputReader.TryGetInput(parameters, "sourceSrs", out var sourceSrs);

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var inputError))
        {
            Log.InvalidInputs(logger, job.OperationId, inputError);
            return JobExecutionResult.InvalidInput($"Invalid reprojection inputs: {inputError}");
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

            var gridCheck = CreateGridCheck(sourceInput, sourceSrs, targetSrs);
            var gridDecision = GdalOutputGridGuard.EvaluateReproject(gridCheck);
            if (!gridDecision.IsAdmitted && !gridDecision.RequiresProbe)
            {
                Log.InvalidInputs(logger, job.OperationId, gridDecision.Error);
                return JobExecutionResult.InvalidInput($"Invalid reprojection inputs: {gridDecision.Error}");
            }

            var inputProbe = await new RasterProbeSession(runner, workspace, opts) { ErrorPrefix = "Invalid reprojection inputs" }
                .StageAndVerifyAsync(sourceInput, inputPath, cancellationToken).ConfigureAwait(false);
            if (!inputProbe.IsAdmitted)
            {
                return inputProbe.Failure!;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdalwarp reprojection", cancellationToken).ConfigureAwait(false);

            var args = new List<string> { "-overwrite", "-of", "GTiff" };
            if (!string.IsNullOrWhiteSpace(sourceSrs) && GdalSrsToken.IsValid(sourceSrs))
            {
                args.Add("-s_srs");
                args.Add(GdalSrsToken.Normalize(sourceSrs));
            }

            args.Add("-t_srs");
            args.Add(GdalSrsToken.Normalize(targetSrs));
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
                    return JobExecutionResult.InvalidInput($"Invalid reprojection inputs: {alphaDecision.Error}");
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
                    "Invalid reprojection inputs",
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
                return JobExecutionResult.Failed(
                    "gdalwarp reported success but produced no output raster.");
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

            await context.ReportProgressAsync(100, "Reprojection completed", cancellationToken).ConfigureAwait(false);

            Log.ReprojectionCompleted(logger, job.OperationId, targetSrs, outputLength);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private GdalOutputGridGuard.ReprojectGridCheck CreateGridCheck(
        GdalRasterInput sourceInput,
        string? sourceSrs,
        string targetSrs)
        => new()
        {
            Source = sourceInput,
            SourceSrs = !string.IsNullOrWhiteSpace(sourceSrs) && GdalSrsToken.IsValid(sourceSrs)
                ? GdalSrsToken.Normalize(sourceSrs)
                : null,
            TargetSrs = GdalSrsToken.Normalize(targetSrs),
            Options = options.CurrentValue,
        };

    private static partial class Log
    {
        [LoggerMessage(9220, LogLevel.Warning,
            "GDAL raster reproject executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9221, LogLevel.Warning,
            "GDAL raster reproject executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9222, LogLevel.Error,
            "GDAL raster reproject executor failed job {OperationId}: gdalwarp exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9223, LogLevel.Error,
            "GDAL raster reproject executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9225, LogLevel.Information,
            "GDAL raster reproject executor completed job {OperationId}: targetSrs={TargetSrs}, bytes={Bytes}")]
        public static partial void ReprojectionCompleted(ILogger logger, string operationId, string targetSrs, long bytes);
    }
}
