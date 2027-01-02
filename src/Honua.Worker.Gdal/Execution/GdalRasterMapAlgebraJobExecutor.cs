// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterMapAlgebraJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterMapAlgebraJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.map-algebra";

    public const string SourceSeparator = "|";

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
        await context.ReportProgressAsync(5, "Parsing map-algebra inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalCalcInputs.TryDecodeSources(parameters, opts.MaxArtifactBytes, out var sources, out var sourcesError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourcesError);
            return JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {sourcesError}");
        }

        // Bound the DECLARED pixel footprint before any file is written or GDAL is
        // invoked, so a compressible GeoTIFF declaring enormous dimensions cannot
        // force a decompression-bomb allocation.
        if (!GdalRasterDimensionGuard.TryAdmitSources(sources, opts, out var dimensionError))
        {
            Log.InvalidInputs(logger, job.OperationId, dimensionError);
            return JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {dimensionError}");
        }

        if (!GdalJobInputReader.TryGetInput(parameters, "expression", out var expression)
            || string.IsNullOrWhiteSpace(expression))
        {
            return JobExecutionResult.InvalidInput("Invalid map-algebra inputs: missing required input 'expression'.");
        }

        if (!MapAlgebraExpression.IsAllowed(expression, sources.Count, out var expressionError))
        {
            Log.InvalidInputs(logger, job.OperationId, expressionError);
            return JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {expressionError}");
        }

        if (TryReadDataTypeAndNoData(parameters, job.OperationId) is var (dataType, explicitNoData, typeOrNoDataFailure)
            && typeOrNoDataFailure is not null)
        {
            return typeOrNoDataFailure;
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Second segment is a fixed relative literal filename, so it can never be
            // rooted and silently discard workspace.
            var outputPath = Path.Join(workspace, "output.tif");
            var sourceNoData = new List<double?>(sources.Count);
            var inputPaths = new List<string>(sources.Count);
            var args = new List<string>(sources.Count * 2 + 8);
            string? inferredDataType = null;
            for (var i = 0; i < sources.Count; i++)
            {
                var letter = (char)('A' + i);
                // Second segment is a generated relative literal (a loop counter, never
                // user input), so it can never be rooted and silently discard workspace.
                var inputPath = Path.Join(workspace, $"input{i.ToString(CultureInfo.InvariantCulture)}.tif");
                var probe = await new RasterProbeSession(runner, workspace, opts) { ErrorPrefix = "Invalid map-algebra inputs" }
                    .StageAndVerifyAsync(sources[i], inputPath, cancellationToken).ConfigureAwait(false);
                if (!probe.IsAdmitted)
                {
                    return probe.Failure!;
                }

                inputPaths.Add(inputPath);
                sourceNoData.Add(GdalNoData.ParseBandNoData(probe.RawJson ?? string.Empty));
                inferredDataType = GdalNoData.UnionBandType(inferredDataType, GdalNoData.ReadBandType(probe.RawJson, 1));
                args.Add($"-{letter}");
                args.Add(inputPath);
            }

            var effectiveDataType = dataType ?? inferredDataType;
            if (ValidateExplicitNoData(explicitNoData, effectiveDataType, job.OperationId) is { } effectiveFailure)
            {
                return effectiveFailure;
            }

            if (dataType is not null)
            {
                args.Add("--type");
                args.Add(dataType);
            }

            // Propagate finite NoData: explicit override, else the first source's
            // band NoData from post-open inspection. Non-finite --NoDataValue turns
            // every masked output pixel to NaN in gdal_calc.py (NaN * 0 == NaN), so
            // fall back to the finite type default probe whenever the inherited
            // sentinel is missing or non-finite. --hideNoData is never used.
            // Skip an inherited nodata value of 0 so valid zero results (unchanged
            // differences, false comparisons) are not masked out as nodata.
            var inheritedNoData = sourceNoData[0] is { } srcNd && srcNd is not 0d ? srcNd : (double?)null;
            var effectiveNoData = explicitNoData ?? inheritedNoData;
            if (effectiveNoData is { } nodata && (!double.IsFinite(nodata) || (effectiveDataType is not null && !GdalNoData.CanHold(effectiveDataType, nodata))))
            {
                effectiveNoData = null;
            }
            var noDataCliLiteral = effectiveNoData?.ToString("R", CultureInfo.InvariantCulture);
            var noDataCalcLiteral = effectiveNoData.HasValue
                ? GdalNoData.FormatBareCalcLiteral(effectiveNoData.Value)
                : null;
            if (effectiveNoData is null)
            {
                var fallback = await GdalNoData.ResolveCalcFallbackNoDataAsync(
                    new GdalNoData.CalcFallbackNoDataRequest
                    {
                        Runner = runner,
                        Context = context,
                        Options = opts,
                        Workspace = workspace,
                        InputPaths = inputPaths,
                        DataType = dataType,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (fallback.Literal is null)
                {
                    return JobExecutionResult.Failed(fallback.ErrorMessage ?? "Could not determine the map-algebra output nodata value.");
                }

                // Preserve native integer literals without a lossy double round trip.
                noDataCliLiteral = fallback.Literal;
                noDataCalcLiteral = fallback.Literal;
            }
            // Validate caller syntax above, then normalize undefined arithmetic to
            // the declared sentinel. Otherwise division by zero can publish NaN/Inf
            // pixels that consumers consider valid under a finite nodata sentinel.
            var calc = expression.Trim();
            // Promote floating intermediates before replacement so Float64 nodata
            // cannot overflow a Float32 expression. Leave integral arrays intact.
            // Reference numpy's members by bare name: gdal_calc builds its eval
            // globals from `dir(gdal_array)` then `dir(numpy)`, so these are bound
            // directly (numpy is applied last and wins any collision). The module
            // name `numpy` is NOT bound by that construction — it only resolves
            // today because gdal_array happens to import it.
            var definedCalc = $"(lambda value: nan_to_num(value.astype(float64),nan={noDataCalcLiteral},posinf={noDataCalcLiteral},neginf={noDataCalcLiteral}) if issubdtype(value.dtype,inexact) else value)(asarray({calc}))";
            for (var i = 0; i < sourceNoData.Count; i++)
            {
                if (sourceNoData[i] is { } inputNoData)
                {
                    definedCalc = GdalNoData.WrapSourceNoDataMask(
                        definedCalc, new((char)('A' + i), inputNoData, noDataCalcLiteral!), dataType);
                }
            }

            args.Add($"--calc={definedCalc}");
            args.Add($"--NoDataValue={noDataCliLiteral}");

            args.Add("--overwrite");
            args.Add("--quiet");
            args.Add("--outfile");
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_calc map algebra", cancellationToken).ConfigureAwait(false);

            using var calcScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "gdal_calc.py", args, workspace, outputPath,
                GeoTiffContentType, "Map-algebra raster",
                "Encoding map-algebra raster artifact", "Map algebra completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private (string? DataType, double? ExplicitNoData, JobExecutionResult? Failure) TryReadDataTypeAndNoData(
        IReadOnlyDictionary<string, string> parameters,
        string operationId)
    {
        string? dataType = null;
        if (GdalJobInputReader.TryGetInput(parameters, "dataType", out var dataTypeRaw)
            && !string.IsNullOrWhiteSpace(dataTypeRaw)
            && !GdalCalcInputs.TryNormalizeDataType(dataTypeRaw, out dataType, out var dataTypeError))
        {
            return (null, null, JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {dataTypeError}"));
        }

        if (!GdalNoData.TryReadExplicitNoData(parameters, out var explicitNoData, out var noDataError))
        {
            return (null, null, JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {noDataError}"));
        }

        return (dataType, explicitNoData, ValidateExplicitNoData(explicitNoData, dataType, operationId));
    }

    private JobExecutionResult? ValidateExplicitNoData(double? explicitNoData, string? effectiveDataType, string operationId)
    {
        if (GdalNoData.ValidateExplicitNoDataForType(explicitNoData, effectiveDataType) is not { } error)
        {
            return null;
        }

        Log.InvalidInputs(logger, operationId, error);
        return JobExecutionResult.InvalidInput($"Invalid map-algebra inputs: {error}");
    }

    private static partial class Log
    {
        [LoggerMessage(9340, LogLevel.Warning,
            "GDAL map-algebra executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9341, LogLevel.Warning,
            "GDAL map-algebra executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
