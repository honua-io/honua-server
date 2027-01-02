// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterSpectralIndexJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterSpectralIndexJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.spectral-index";

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    // Matches GDAL's DefaultNDVLookup[GDT_Float32] so masked outputs stay finite
    // when any input band declares a nodata value.
    private const double DefaultFloat32NoData = -3.4028234663852886e+38;

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    public static readonly FrozenSet<string> SupportedIndices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ndvi", "ndwi", "ndbi", "savi", "evi",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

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
        await context.ReportProgressAsync(5, "Parsing spectral-index inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "index", out var indexRaw)
            || string.IsNullOrWhiteSpace(indexRaw))
        {
            return JobExecutionResult.InvalidInput("Invalid spectral-index inputs: missing required input 'index'.");
        }

        var index = indexRaw.Trim().ToLowerInvariant();
        if (!SupportedIndices.Contains(index))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid spectral-index inputs: 'index' value '{indexRaw}' is not supported (NDVI, NDWI, NDBI, SAVI, EVI).");
        }

        // Each preset declares the ordered band roles it needs (bound to A, B, C…)
        // and a builder for the trusted calc expression.
        if (!TryBuildIndex(index, parameters, out var roles, out var calc, out var buildError))
        {
            return JobExecutionResult.InvalidInput($"Invalid spectral-index inputs: {buildError}");
        }

        if (!GdalNoData.TryReadExplicitNoData(parameters, out var explicitNoData, out var noDataError))
        {
            return JobExecutionResult.InvalidInput($"Invalid spectral-index inputs: {noDataError}");
        }

        if (GdalNoData.ValidateExplicitNoDataForType(explicitNoData, "Float32") is { } noDataRangeError)
        {
            return JobExecutionResult.InvalidInput($"Invalid spectral-index inputs: {noDataRangeError}");
        }

        var rasterInputs = new List<GdalRasterInput>(roles.Count);
        for (var i = 0; i < roles.Count; i++)
        {
            if (!GdalJobInputReader.TryGetRasterInput(parameters, roles[i], opts, out var rasterInput, out var roleError))
            {
                Log.InvalidInputs(logger, job.OperationId, roleError);
                return JobExecutionResult.InvalidInput($"Invalid spectral-index inputs: {roleError}");
            }

            // Bound the DECLARED pixel footprint before writing any file or
            // invoking GDAL so a compressible GeoTIFF declaring enormous
            // dimensions cannot force a decompression-bomb allocation.
            if (!rasterInput.TryAdmit(opts, out var dimensionError))
            {
                Log.InvalidInputs(logger, job.OperationId, dimensionError);
                return JobExecutionResult.InvalidInput($"Invalid spectral-index inputs: {dimensionError}");
            }

            rasterInputs.Add(rasterInput);
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Second segment is a fixed relative literal filename, so it can never be
            // rooted and silently discard workspace.
            var outputPath = Path.Join(workspace, "output.tif");
            string? firstInputInfoJson = null;
            var anyInputHasNoData = false;
            var args = new List<string>(roles.Count * 2 + 8);
            for (var i = 0; i < roles.Count; i++)
            {
                var letter = (char)('A' + i);
                var inputPath = Path.Join(workspace, $"{roles[i]}.tif");
                var (infoJson, bandFailure) = await StageAndVerifyBandAsync(
                    new BandStageRequest
                    {
                        Role = roles[i],
                        Source = rasterInputs[i],
                        InputPath = inputPath,
                        Workspace = workspace,
                        Options = opts,
                        OperationId = job.OperationId,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (bandFailure is not null)
                {
                    return bandFailure;
                }

                if (i == 0)
                {
                    firstInputInfoJson = infoJson;
                }

                anyInputHasNoData |= GdalNoData.HasAnyBandNoData(infoJson);

                args.Add($"-{letter}");
                args.Add(inputPath);
            }

            args.Add("--type");
            args.Add("Float32");

            // Propagate NoData: explicit override, else the first band-role raster's
            // band NoData from post-open inspection. Non-finite --NoDataValue turns
            // every masked output pixel to NaN in gdal_calc.py (NaN * 0 == NaN), so
            // substitute a finite Float32 sentinel whenever any input declares nodata.
            // Skip an inherited nodata value of 0 so valid zero index results are not masked out.
            var inheritedNoData = firstInputInfoJson is null ? null : GdalNoData.ParseBandNoData(firstInputInfoJson);
            if (inheritedNoData is 0d)
            {
                inheritedNoData = null;
            }

            var effectiveNoData = explicitNoData ?? inheritedNoData ?? double.NaN;
            if (!double.IsFinite(effectiveNoData) && anyInputHasNoData)
            {
                effectiveNoData = DefaultFloat32NoData;
            }
            // Undefined indices must be invalid to raster consumers, not merely
            // NaN pixels tagged as valid under a different nodata sentinel.
            var noDataLiteral = GdalNoData.FormatNumpyCalcLiteral(effectiveNoData);
            args.Add("--calc");
            args.Add($"numpy.nan_to_num({calc},nan={noDataLiteral},posinf={noDataLiteral},neginf={noDataLiteral})");
            GdalNoData.AppendNoDataArg(args, effectiveNoData);

            args.Add("--overwrite");
            args.Add("--quiet");
            args.Add("--outfile");
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, $"Running gdal_calc {index}", cancellationToken).ConfigureAwait(false);

            using var calcScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "gdal_calc.py", args, workspace, outputPath,
                GeoTiffContentType, "Spectral-index raster",
                "Encoding spectral-index raster artifact", "Spectral index completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private readonly record struct BandStageRequest
    {
        public required string Role { get; init; }
        public required GdalRasterInput Source { get; init; }
        public required string InputPath { get; init; }
        public required string Workspace { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required string OperationId { get; init; }
    }

    private async Task<(string? InfoJson, JobExecutionResult? Failure)> StageAndVerifyBandAsync(
        BandStageRequest request,
        CancellationToken cancellationToken)
    {
        var probeSession = new RasterProbeSession(runner, request.Workspace, request.Options)
        {
            ErrorPrefix = "Invalid spectral-index inputs",
        };

        if (request.Source.InlineBytes is not null)
        {
            var inlineProbe = await probeSession
                .StageAndVerifyAsync(request.Source, request.InputPath, cancellationToken)
                .ConfigureAwait(false);
            return inlineProbe.IsAdmitted ? (inlineProbe.RawJson, null) : (null, inlineProbe.Failure!);
        }

        // Verify the remote object's metadata and dimension/block bounds BEFORE
        // gdal_translate decodes or stages pixels into local scratch.
        using var remoteInputScope = GdalRemoteInputScope.Trust(request.Source.ReferencedPath);
        var remoteProbe = await probeSession
            .VerifyPathAsync(request.Source.ReferencedPath!, request.Source.ExpectedETag, cancellationToken)
            .ConfigureAwait(false);
        if (!remoteProbe.IsAdmitted)
        {
            return (null, remoteProbe.Failure!);
        }

        var stageFailure = await StageRemoteBandAsync(request, cancellationToken).ConfigureAwait(false);
        return stageFailure is not null ? (null, stageFailure) : (remoteProbe.RawJson, null);
    }

    private async Task<JobExecutionResult?> StageRemoteBandAsync(
        BandStageRequest request,
        CancellationToken cancellationToken)
    {
        var stageArgs = new List<string> { "-of", "GTiff" };
        request.Source.AddReadPin(stageArgs);
        stageArgs.Add(request.Source.ReferencedPath!);
        stageArgs.Add(request.InputPath);

        using var stageTimeoutCts = new CancellationTokenSource(request.Options.ToolTimeout);
        using var stageLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stageTimeoutCts.Token);
        GdalCommandResult stageResult;
        try
        {
            using var stageDriverScope = GdalDriverAllowlistScope.AllowRasterTool(request.Options, "GTiff");
            stageResult = await GdalRasterDriverAllowlist
                .RunAsync(runner, "gdal_translate", stageArgs, request.Options, request.Workspace, stageLinked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stageTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.ToolTimedOut(logger, request.OperationId, request.Options.ToolTimeout);
            return JobExecutionResult.Failed(
                $"gdal_translate timed out after {request.Options.ToolTimeout} while staging raster source '{request.Role}'.");
        }

        if (!stageResult.Succeeded || !File.Exists(request.InputPath))
        {
            return JobExecutionResult.Failed(
                $"Raster source '{request.Role}' failed its pinned worker read: "
                + GdalErrorSanitizer.Sanitize(stageResult.StandardError, request.Workspace));
        }

        return null;
    }

    private static bool TryBuildIndex(
        string index,
        IReadOnlyDictionary<string, string> parameters,
        out IReadOnlyList<string> roles,
        out string calc,
        out string failure)
    {
        roles = [];
        calc = "";
        failure = "";

        switch (index)
        {
            case "ndvi":
                roles = ["nir", "red"];
                calc = "(1.0*A-B)/(1.0*A+B)";
                return true;
            case "ndwi":
                roles = ["green", "nir"];
                calc = "(1.0*A-B)/(1.0*A+B)";
                return true;
            case "ndbi":
                roles = ["swir", "nir"];
                calc = "(1.0*A-B)/(1.0*A+B)";
                return true;
            case "savi":
                {
                    if (!TryReadL(parameters, out var l, out failure))
                    {
                        return false;
                    }
                    var lLiteral = l.ToString("R", CultureInfo.InvariantCulture);
                    roles = ["nir", "red"];
                    calc = $"((1.0*A-B)/(1.0*A+B+{lLiteral}))*(1.0+{lLiteral})";
                    return true;
                }
            case "evi":
                roles = ["nir", "red", "blue"];
                calc = "2.5*((1.0*A-B)/(1.0*A+6.0*B-7.5*C+1.0))";
                return true;
            default:
                failure = $"unsupported index '{index}'";
                return false;
        }
    }

    private static bool TryReadL(IReadOnlyDictionary<string, string> parameters, out double l, out string failure)
    {
        l = 0.5;
        failure = "";
        if (!GdalJobInputReader.TryGetInput(parameters, "L", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed < 0d || parsed > 1d)
        {
            failure = $"SAVI soil factor 'L' must be in the closed range [0, 1]; got '{raw}'";
            return false;
        }

        l = parsed;
        return true;
    }

    private static partial class Log
    {
        [LoggerMessage(9350, LogLevel.Warning,
            "GDAL spectral-index executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9351, LogLevel.Warning,
            "GDAL spectral-index executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9352, LogLevel.Error,
            "GDAL spectral-index executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);
    }
}
