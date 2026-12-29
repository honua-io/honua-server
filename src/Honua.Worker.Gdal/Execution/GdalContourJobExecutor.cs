// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalContourJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalContourJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "surface.contour";

    private const string GeoJsonContentType = "application/geo+json";
    private const double MinContourInterval = 1e-5d;
    private const double MaxContourLevels = 10_000d;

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
        await context.ReportProgressAsync(5, "Parsing contour inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "interval", out var intervalRaw) || string.IsNullOrWhiteSpace(intervalRaw))
        {
            return JobExecutionResult.InvalidInput("Invalid contour inputs: missing required input 'interval'.");
        }

        if (!double.TryParse(intervalRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var interval)
            || !double.IsFinite(interval) || interval < MinContourInterval)
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid contour inputs: 'interval' must be a finite number >= {MinContourInterval.ToString("G", CultureInfo.InvariantCulture)}; got '{intervalRaw}'.");
        }

        double? offset = null;
        if (GdalJobInputReader.TryGetInput(parameters, "base", out var baseRaw) && !string.IsNullOrWhiteSpace(baseRaw))
        {
            if (!double.TryParse(baseRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || double.IsNaN(parsed) || double.IsInfinity(parsed))
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid contour inputs: 'base' must be a finite number; got '{baseRaw}'.");
            }
            offset = parsed;
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid contour inputs: {sourceError}");
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Both second segments are fixed relative literal filenames, so they can
            // never be rooted and silently discard workspace.
            var inputPath = sourceInput.ReferencedPath ?? Path.Join(workspace, "input.tif");
            using var remoteInputScope = GdalRemoteInputScope.Trust(sourceInput.ReferencedPath);
            var outputPath = Path.Join(workspace, "output.geojson");
            // Bound the DECLARED pixel footprint before invoking GDAL so a
            // compressible GeoTIFF declaring enormous dimensions cannot force a
            // decompression-bomb allocation.
            if (!sourceInput.TryAdmit(opts, out var dimensionError))
            {
                return JobExecutionResult.InvalidInput($"Invalid raster input: {dimensionError}");
            }

            var probe = await new RasterProbeSession(runner, workspace, opts)
                .StageAndVerifyAsync(sourceInput, inputPath, cancellationToken).ConfigureAwait(false);
            if (!probe.IsAdmitted)
            {
                return probe.Failure!;
            }

            if (ValidateContourLevelBudget(probe.RawJson, interval) is { } levelError)
            {
                return JobExecutionResult.InvalidInput($"Invalid contour inputs: {levelError}");
            }

            var args = new List<string>
            {
                "-a", "ELEV",
                "-i", interval.ToString("R", CultureInfo.InvariantCulture),
                "-f", "GeoJSON",
            };
            if (offset.HasValue)
            {
                args.Add("-off");
                args.Add(offset.Value.ToString("R", CultureInfo.InvariantCulture));
            }
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_contour", cancellationToken).ConfigureAwait(false);

            using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GeoJSON");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "gdal_contour", args, workspace, outputPath,
                GeoJsonContentType, "Contour vector",
                "Encoding contour vector artifact", "Contour completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static string? ValidateContourLevelBudget(string? gdalInfoJson, double interval)
    {
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(gdalInfoJson);
            if (!document.RootElement.TryGetProperty("bands", out var bands)
                || bands.ValueKind != JsonValueKind.Array
                || bands.GetArrayLength() == 0)
            {
                return null;
            }

            var firstBand = bands[0];
            var min = ReadRangeBound(firstBand, "computedMin", "minimum");
            var max = ReadRangeBound(firstBand, "computedMax", "maximum");
            if (min is null || max is null)
            {
                return null;
            }

            var levels = (max.Value - min.Value) / interval;
            if (!double.IsFinite(levels) || levels > MaxContourLevels)
            {
                return $"contour interval '{interval.ToString("G", CultureInfo.InvariantCulture)}' exceeds the maximum of {MaxContourLevels.ToString("0", CultureInfo.InvariantCulture)} levels.";
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static double? ReadRangeBound(JsonElement band, string primary, string fallback)
    {
        if ((band.TryGetProperty(primary, out var prop) || band.TryGetProperty(fallback, out prop))
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetDouble(out var value)
            && double.IsFinite(value))
        {
            return value;
        }

        return null;
    }

    private static partial class Log
    {
        [LoggerMessage(9380, LogLevel.Warning,
            "GDAL contour executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9381, LogLevel.Warning,
            "GDAL contour executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
