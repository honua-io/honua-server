// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalViewshedJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalViewshedJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "surface.viewshed";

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
        await context.ReportProgressAsync(5, "Parsing viewshed inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!TryReadFinite(parameters, "observerX", out var observerX, out var oxError))
        {
            return JobExecutionResult.InvalidInput($"Invalid viewshed inputs: {oxError}");
        }

        if (!TryReadFinite(parameters, "observerY", out var observerY, out var oyError))
        {
            return JobExecutionResult.InvalidInput($"Invalid viewshed inputs: {oyError}");
        }

        if (!TryReadOptionalNonNegative(parameters, "observerHeight", 2.0, out var observerHeight, out var ohError))
        {
            return JobExecutionResult.InvalidInput($"Invalid viewshed inputs: {ohError}");
        }

        if (!TryReadOptionalNonNegative(parameters, "targetHeight", 0.0, out var targetHeight, out var thError))
        {
            return JobExecutionResult.InvalidInput($"Invalid viewshed inputs: {thError}");
        }

        double? maxDistance = null;
        if (GdalJobInputReader.TryGetInput(parameters, "maxDistance", out var maxRaw) && !string.IsNullOrWhiteSpace(maxRaw))
        {
            if (!double.TryParse(maxRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed <= 0d)
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid viewshed inputs: 'maxDistance' must be a positive finite number; got '{maxRaw}'.");
            }
            maxDistance = parsed;
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid viewshed inputs: {sourceError}");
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

            if (sourceInput.InlineBytes is { } inlineBytes)
            {
                await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
            }

            var probe = await GdalRasterInputProbe.VerifyAsync(
                new RasterInputProbeRequest
                {
                    Runner = runner,
                    InputPath = inputPath,
                    Workspace = workspace,
                    Options = opts,
                    ExpectedETag = sourceInput.ExpectedETag,
                },
                cancellationToken).ConfigureAwait(false);
            if (!probe.IsAdmitted)
            {
                return probe.Failure!;
            }

            var args = new List<string>
            {
                "-of", "GTiff",
                // The GDAL default uses 0 for both hidden and out-of-range
                // cells. Keep unevaluated cells distinct from a visibility
                // result, and expose their validity through TIFF nodata.
                "-a_nodata", "127",
                "-ov", "127",
                "-ox", observerX.ToString("R", CultureInfo.InvariantCulture),
                "-oy", observerY.ToString("R", CultureInfo.InvariantCulture),
                "-oz", observerHeight.ToString("R", CultureInfo.InvariantCulture),
                "-tz", targetHeight.ToString("R", CultureInfo.InvariantCulture),
            };
            if (maxDistance.HasValue)
            {
                args.Add("-md");
                args.Add(maxDistance.Value.ToString("R", CultureInfo.InvariantCulture));
            }
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_viewshed", cancellationToken).ConfigureAwait(false);

            using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "gdal_viewshed", args, workspace, outputPath,
                GeoTiffContentType, "Viewshed raster",
                "Encoding viewshed raster artifact", "Viewshed completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static bool TryReadFinite(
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

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || double.IsNaN(value) || double.IsInfinity(value))
        {
            failure = $"{name} must be a finite number; got '{raw}'";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionalNonNegative(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        double defaultValue,
        out double value,
        out string failure)
    {
        value = defaultValue;
        failure = "";
        if (!GdalJobInputReader.TryGetInput(parameters, name, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || double.IsNaN(value) || double.IsInfinity(value) || value < 0d)
        {
            failure = $"{name} must be a non-negative finite number; got '{raw}'";
            value = defaultValue;
            return false;
        }

        return true;
    }

    private static partial class Log
    {
        [LoggerMessage(9390, LogLevel.Warning,
            "GDAL viewshed executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9391, LogLevel.Warning,
            "GDAL viewshed executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
