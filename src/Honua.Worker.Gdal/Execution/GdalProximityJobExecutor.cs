// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalProximityJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalProximityJobExecutor> logger) : IProcessExecutor
{
    public const string DistanceProcessId = "proximity.euclidean-distance";

    public const string AllocationProcessId = "proximity.euclidean-allocation";

    public const string AllocationScriptName = "gdal_euclidean_allocation.py";

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    private static readonly FrozenSet<string> HandledProcessIds = new HashSet<string>(StringComparer.Ordinal)
    {
        DistanceProcessId,
        AllocationProcessId,
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    private static readonly FrozenSet<string> DistanceUnits = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "GEO",
        "PIXEL",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyCollection<string> SupportedProcessIds => HandledProcessIds;

    public IReadOnlySet<string> ProcessIds => HandledProcessIds;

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
        if (processId is null || !HandledProcessIds.Contains(processId))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the proximity executor.");
        }

        var isAllocation = string.Equals(processId, AllocationProcessId, StringComparison.Ordinal);

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing proximity inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        var distUnits = "GEO";
        if (GdalJobInputReader.TryGetInput(parameters, "distUnits", out var distUnitsRaw)
            && !string.IsNullOrWhiteSpace(distUnitsRaw))
        {
            if (!DistanceUnits.Contains(distUnitsRaw.Trim()))
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid proximity inputs: 'distUnits' value '{distUnitsRaw}' is not in the allowed set (GEO, PIXEL).");
            }
            distUnits = distUnitsRaw.Trim().ToUpperInvariant();
        }

        double? maxDistance = null;
        if (GdalJobInputReader.TryGetInput(parameters, "maxDistance", out var maxRaw) && !string.IsNullOrWhiteSpace(maxRaw))
        {
            if (!TryParsePositive(maxRaw, out var parsed))
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid proximity inputs: 'maxDistance' must be a positive finite number; got '{maxRaw}'.");
            }
            maxDistance = parsed;
        }

        string? values = null;
        if (GdalJobInputReader.TryGetInput(parameters, "values", out var valuesRaw) && !string.IsNullOrWhiteSpace(valuesRaw)
            && !TryNormalizeValues(valuesRaw, out values, out var valuesError))
        {
            return JobExecutionResult.InvalidInput($"Invalid proximity inputs: {valuesError}");
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid proximity inputs: {sourceError}");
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

            if (isAllocation)
            {
                // Copy the script into the mounted workspace so container execution can read it.
                var scriptPath = Path.Join(workspace, AllocationScriptName);
                File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", AllocationScriptName), scriptPath, overwrite: true);
                var allocArgs = new List<string>
                {
                    scriptPath,
                    inputPath,
                    outputPath,
                    "--dist-units", distUnits,
                    "--allowed-drivers", GdalRasterDriverAllowlist.FormatAllowedDriversOption(opts),
                };
                if (maxDistance.HasValue)
                {
                    allocArgs.Add("--max-distance");
                    allocArgs.Add(maxDistance.Value.ToString("R", CultureInfo.InvariantCulture));
                }
                if (values is not null)
                {
                    allocArgs.Add("--values");
                    allocArgs.Add(values);
                }
                if (!string.IsNullOrWhiteSpace(sourceInput.ExpectedETag))
                {
                    allocArgs.Add("--http-if-match");
                    allocArgs.Add(sourceInput.ExpectedETag);
                }

                cancellationToken.ThrowIfCancellationRequested();
                await context.ReportProgressAsync(40, "Running euclidean allocation", cancellationToken).ConfigureAwait(false);

                using var allocScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
                return await GdalToolExecution.RunAndPublishAsync(
                    runner, context, opts, logger, job.OperationId,
                    "python3", allocArgs, workspace, outputPath,
                    GeoTiffContentType, "Allocation raster",
                    "Encoding allocation raster artifact", "Allocation completed",
                    cancellationToken).ConfigureAwait(false);
            }

            const string DistanceScriptName = "gdal_euclidean_distance.py";
            var distanceScriptPath = Path.Join(workspace, DistanceScriptName);
            File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", DistanceScriptName), distanceScriptPath, overwrite: true);
            var args = new List<string>
            {
                distanceScriptPath,
                "--allowed-drivers", GdalRasterDriverAllowlist.FormatAllowedDriversOption(opts),
                "-of", "GTiff",
                "-ot", "Float32",
                "-distunits", distUnits,
                // GDAL otherwise fills beyond-max-distance cells with 65535
                // without declaring band nodata metadata. A negative sentinel
                // cannot collide with a valid nonnegative Euclidean distance.
                "-nodata", "-9999",
            };
            if (maxDistance.HasValue)
            {
                args.Add("-maxdist");
                args.Add(maxDistance.Value.ToString("R", CultureInfo.InvariantCulture));
            }
            if (values is not null)
            {
                args.Add("-values");
                args.Add(values);
            }
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_proximity", cancellationToken).ConfigureAwait(false);

            using var distScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "python3", args, workspace, outputPath,
                GeoTiffContentType, "Proximity raster",
                "Encoding proximity raster artifact", "Proximity completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static bool TryNormalizeValues(string raw, out string? values, out string failure)
    {
        values = null;
        failure = "";
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            failure = "'values' must list one or more comma-separated integer pixel values";
            return false;
        }

        var normalized = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                failure = $"'values' entry '{part}' is not an integer";
                return false;
            }
            normalized.Add(value.ToString(CultureInfo.InvariantCulture));
        }

        values = string.Join(',', normalized);
        return true;
    }

    private static bool TryParsePositive(string raw, out double value)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value) && !double.IsInfinity(value) && value > 0d;

    private static partial class Log
    {
        [LoggerMessage(9370, LogLevel.Warning,
            "GDAL proximity executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9371, LogLevel.Warning,
            "GDAL proximity executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
