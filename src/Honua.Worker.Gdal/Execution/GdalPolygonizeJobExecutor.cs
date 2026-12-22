// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalPolygonizeJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalPolygonizeJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "conversion.polygonize";

    private const string GeoJsonContentType = "application/geo+json";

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
        await context.ReportProgressAsync(5, "Parsing polygonize inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        var band = 1;
        if (GdalJobInputReader.TryGetInput(parameters, "band", out var bandRaw) && !string.IsNullOrWhiteSpace(bandRaw)
            && (!int.TryParse(bandRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out band) || band < 1))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid polygonize inputs: 'band' must be a positive integer; got '{bandRaw}'.");
        }

        var eightConnected = false;
        if (GdalJobInputReader.TryGetInput(parameters, "connectedness", out var connRaw) && !string.IsNullOrWhiteSpace(connRaw))
        {
            var conn = connRaw.Trim();
            if (string.Equals(conn, "8", StringComparison.Ordinal))
            {
                eightConnected = true;
            }
            else if (!string.Equals(conn, "4", StringComparison.Ordinal))
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid polygonize inputs: 'connectedness' must be 4 or 8; got '{connRaw}'.");
            }
        }

        var fieldName = "DN";
        if (GdalJobInputReader.TryGetInput(parameters, "fieldName", out var fieldRaw) && !string.IsNullOrWhiteSpace(fieldRaw))
        {
            if (!GdalFieldName.IsValid(fieldRaw))
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid polygonize inputs: 'fieldName' must match ^[A-Za-z_][A-Za-z0-9_]*$; got '{fieldRaw}'.");
            }
            fieldName = fieldRaw.Trim();
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid polygonize inputs: {sourceError}");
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

            if (!TryValidateIntegerBand(probe.RawJson, band, out var bandTypeError))
            {
                Log.InvalidInputs(logger, job.OperationId, bandTypeError);
                return JobExecutionResult.InvalidInput($"Invalid polygonize inputs: {bandTypeError}");
            }

            // gdal_polygonize.py [-8] -b band -f fmt -q raster out_file layer fieldname.
            var args = new List<string>();
            if (eightConnected)
            {
                args.Add("-8");
            }
            args.Add("-b");
            args.Add(band.ToString(CultureInfo.InvariantCulture));
            args.Add("-f");
            args.Add("GeoJSON");
            args.Add("-q");
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(outputPath);
            args.Add("polygonized");
            args.Add(fieldName);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_polygonize", cancellationToken).ConfigureAwait(false);

            using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GeoJSON");
            return await GdalToolExecution.RunAndPublishAsync(
                eightConnected ? new ValidPolygonRunner(runner, context,
                    context is GdalStagedOutputContext ? opts.MaxStagedArtifactBytes : opts.MaxArtifactBytes) : runner,
                context, opts, logger, job.OperationId,
                "gdal_polygonize.py", args, workspace, outputPath,
                GeoJsonContentType, "Polygonized vector",
                "Encoding polygonized vector artifact", "Polygonize completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    // Eight-connected cells may touch only at a corner. GDAL polygonization
    // represents that region as a self-touching ring; publish a valid MultiPolygon
    // with the same region/class instead. Both commands share the caller's timeout
    // and cancellation fence, and no intermediate artifact is published.
    private sealed class ValidPolygonRunner(
        IGdalCommandRunner inner, IJobExecutionContext context, long maxBytes) : IGdalCommandRunner
    {
        public async Task<GdalCommandResult> RunAsync(string tool, IReadOnlyList<string> arguments,
            string workingDirectory, CancellationToken cancellationToken)
        {
            var result = await inner.RunAsync(tool, arguments, workingDirectory, cancellationToken).ConfigureAwait(false);
            var raw = Path.Join(workingDirectory, "output.geojson");
            if (!result.Succeeded || !File.Exists(raw) || new FileInfo(raw).Length == 0)
            {
                return result;
            }
            if (new FileInfo(raw).Length > maxBytes)
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "Polygonized output exceeds the configured output byte limit." };
            }

            var valid = Path.Join(workingDirectory, "valid.geojson");
            var args = GdalVectorDriverAllowlist.PrefixArguments(
                ["GeoJSON"],
                ["-f", "GeoJSON", "-makevalid", valid, raw]);
            await GdalCommandLog.LogCommandAsync(context, "ogr2ogr", args, workingDirectory, cancellationToken).ConfigureAwait(false);
            using var ogrScope = GdalDriverAllowlistScope.Allow("GeoJSON");
            result = await inner.RunAsync("ogr2ogr", args, workingDirectory, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return result;
            }
            if (!File.Exists(valid) || new FileInfo(valid).Length == 0)
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "Polygon validity conversion produced no output." };
            }
            File.Move(valid, raw, overwrite: true);
            return result;
        }
    }

    private static bool TryValidateIntegerBand(string? gdalInfoJson, int band, out string error)
    {
        error = string.Empty;
        var bandType = GdalNoData.ReadBandType(gdalInfoJson, band);
        if (bandType is null)
        {
            return true;
        }

        var isInteger = bandType.ToUpperInvariant() switch
        {
            "BYTE" or "INT8" or "UINT16" or "INT16" or "UINT32" or "INT32" or "UINT64" or "INT64" => true,
            _ => false,
        };
        if (!isInteger)
        {
            error = $"band {band.ToString(CultureInfo.InvariantCulture)} has type '{bandType}'; gdal_polygonize.py supports integer bands only and would convert fractional values to integers";
            return false;
        }

        return true;
    }

    private static partial class Log
    {
        [LoggerMessage(9400, LogLevel.Warning,
            "GDAL polygonize executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9401, LogLevel.Warning,
            "GDAL polygonize executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
