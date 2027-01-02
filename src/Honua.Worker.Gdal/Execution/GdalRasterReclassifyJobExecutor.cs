// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterReclassifyJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterReclassifyJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.reclassify";

    public const string EntrySeparator = ";";

    public const string RangeSeparator = "..";

    public const int MaxRemapEntries = 256;

    public const int MaxRemapLength = 16_384;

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
        await context.ReportProgressAsync(5, "Parsing reclassify inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "remap", out var remap) || string.IsNullOrWhiteSpace(remap))
        {
            return JobExecutionResult.InvalidInput("Invalid reclassify inputs: missing required input 'remap'.");
        }

        if (!TryBuildCalc(remap, parameters, out var calc, out var remapError))
        {
            Log.InvalidInputs(logger, job.OperationId, remapError);
            return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {remapError}");
        }

        string? dataType = null;
        if (GdalJobInputReader.TryGetInput(parameters, "dataType", out var dataTypeRaw)
            && !string.IsNullOrWhiteSpace(dataTypeRaw)
            && !GdalCalcInputs.TryNormalizeDataType(dataTypeRaw, out dataType, out var dataTypeError))
        {
            return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {dataTypeError}");
        }

        if (!GdalNoData.TryReadExplicitNoData(parameters, out var explicitNoData, out var noDataError))
        {
            return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {noDataError}");
        }

        if (ValidateExplicitNoData(explicitNoData, dataType, job.OperationId) is { } explicitNoDataFailure)
        {
            return explicitNoDataFailure;
        }

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {sourceError}");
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
                Log.InvalidInputs(logger, job.OperationId, dimensionError);
                return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {dimensionError}");
            }

            var probe = await new RasterProbeSession(runner, workspace, opts) { ErrorPrefix = "Invalid reclassify inputs" }
                .StageAndVerifyAsync(sourceInput, inputPath, cancellationToken).ConfigureAwait(false);
            if (!probe.IsAdmitted)
            {
                return probe.Failure!;
            }

            var args = new List<string>
            {
                "--calc", calc,
            };
            sourceInput.AddReadPin(args);
            args.Add("-A");
            args.Add(inputPath);
            dataType ??= GdalReclassifyDataType.Resolve(probe.RawJson, (remap, parameters));
            if (dataType is not null)
            {
                args.Add("--type");
                args.Add(dataType);
            }

            var request = new ReclassifyNoDataRequest
            {
                Args = args,
                Context = context,
                Options = opts,
                Workspace = workspace,
                InputPath = inputPath,
                OutputPath = outputPath,
                OperationId = job.OperationId,
                DataType = dataType,
                ExplicitNoData = explicitNoData,
                ProbeJson = probe.RawJson,
            };
            return await RunReclassifyCalcAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    public static bool TryBuildCalc(
        string remap,
        IReadOnlyDictionary<string, string> parameters,
        out string calc,
        out string failure)
    {
        calc = "";
        failure = "";

        var defaultExpr = "A";
        if (GdalJobInputReader.TryGetInput(parameters, "defaultValue", out var defaultRaw)
            && !string.IsNullOrWhiteSpace(defaultRaw))
        {
            if (!TryParseNumber(defaultRaw, out var defaultValue))
            {
                failure = $"'defaultValue' must be a finite number; got '{defaultRaw}'";
                return false;
            }
            defaultExpr = Literal(defaultValue);
        }

        if (remap.Length > MaxRemapLength)
        {
            failure = $"'remap' exceeds the maximum length of {MaxRemapLength.ToString(CultureInfo.InvariantCulture)} characters";
            return false;
        }

        var entries = remap.Split(
            EntrySeparator,
            MaxRemapEntries + 1,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            failure = $"'remap' must list at least one 'key:value' entry separated by '{EntrySeparator}'";
            return false;
        }

        if (entries.Length > MaxRemapEntries)
        {
            failure = $"'remap' exceeds the maximum of {MaxRemapEntries.ToString(CultureInfo.InvariantCulture)} entries";
            return false;
        }

        var conditions = new List<(string Condition, string Output)>(entries.Length);
        foreach (var entry in entries)
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == entry.Length - 1)
            {
                failure = $"remap entry '{entry}' must have the form 'value:newValue' or 'lo..hi:newValue'";
                return false;
            }

            var keyPart = entry[..colon].Trim();
            var valuePart = entry[(colon + 1)..].Trim();

            if (!TryParseNumber(valuePart, out var output))
            {
                failure = $"remap entry '{entry}' has a non-numeric output value '{valuePart}'";
                return false;
            }

            string condition;
            var rangeIndex = keyPart.IndexOf(RangeSeparator, StringComparison.Ordinal);
            if (rangeIndex >= 0)
            {
                var loRaw = keyPart[..rangeIndex].Trim();
                var hiRaw = keyPart[(rangeIndex + RangeSeparator.Length)..].Trim();
                if (!TryParseNumber(loRaw, out var lo) || !TryParseNumber(hiRaw, out var hi))
                {
                    failure = $"remap entry '{entry}' has a non-numeric range bound";
                    return false;
                }
                if (hi <= lo)
                {
                    failure = $"remap entry '{entry}' must have lo < hi";
                    return false;
                }
                condition = $"(A>={Literal(lo)})&(A<{Literal(hi)})";
            }
            else
            {
                if (!TryParseNumber(keyPart, out var value))
                {
                    failure = $"remap entry '{entry}' has a non-numeric key '{keyPart}'";
                    return false;
                }
                condition = $"(A=={Literal(value)})";
            }

            conditions.Add((condition, Literal(output)));
        }

        // Build nested where(cond, output, <rest>) in O(N) via linear appends.
        var builder = new StringBuilder((conditions.Count * 32) + defaultExpr.Length);
        for (var i = 0; i < conditions.Count; i++)
        {
            var (condition, output) = conditions[i];
            builder.Append("where(");
            builder.Append(condition);
            builder.Append(',');
            builder.Append(output);
            builder.Append(',');
        }

        builder.Append(defaultExpr);
        builder.Append(')', conditions.Count);

        calc = builder.ToString();
        return true;
    }

    private readonly record struct ReclassifyNoDataRequest
    {
        public required List<string> Args { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required string Workspace { get; init; }
        public required string InputPath { get; init; }
        public required string OutputPath { get; init; }
        public required string OperationId { get; init; }
        public string? DataType { get; init; }
        public double? ExplicitNoData { get; init; }
        public string? ProbeJson { get; init; }
    }

    private async Task<JobExecutionResult> RunReclassifyCalcAsync(
        ReclassifyNoDataRequest request,
        CancellationToken cancellationToken)
    {
        var noDataFailure = await ApplyReclassifyNoDataAsync(request, cancellationToken).ConfigureAwait(false);
        if (noDataFailure is not null)
        {
            return noDataFailure;
        }

        request.Args.Add("--overwrite");
        request.Args.Add("--quiet");
        request.Args.Add("--outfile");
        request.Args.Add(request.OutputPath);

        cancellationToken.ThrowIfCancellationRequested();
        await request.Context.ReportProgressAsync(40, "Running gdal_calc reclassify", cancellationToken).ConfigureAwait(false);

        using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(request.Options, "GTiff");
        return await GdalToolExecution.RunAndPublishAsync(
            runner, request.Context, request.Options, logger, request.OperationId,
            "gdal_calc.py", request.Args, request.Workspace, request.OutputPath,
            GeoTiffContentType, "Reclassified raster",
            "Encoding reclassified raster artifact", "Reclassify completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobExecutionResult?> ApplyReclassifyNoDataAsync(
        ReclassifyNoDataRequest request,
        CancellationToken cancellationToken)
    {
        var sourceType = GdalNoData.ReadBandType(request.ProbeJson, 1);
        var effectiveType = request.DataType ?? sourceType;
        if (ValidateExplicitNoData(request.ExplicitNoData, effectiveType, request.OperationId) is { } explicitFailure)
        {
            return explicitFailure;
        }

        var sourceNoData = request.ProbeJson is null ? null : GdalNoData.ParseBandNoData(request.ProbeJson);
        var noPixelCanMatchSourceNoData = sourceNoData is { } declaredNoData && sourceType is not null
            && !GdalNoData.CanHold(sourceType, declaredNoData);
        if (noPixelCanMatchSourceNoData)
        {
            sourceNoData = null;
        }

        var (literal, failure) = await ResolveReclassifyNoDataLiteralAsync(request, sourceNoData, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (sourceNoData is { } srcNd && literal is not null)
        {
            request.Args[1] = GdalNoData.WrapSourceNoDataMask(request.Args[1], new('A', srcNd, literal), request.DataType);
        }

        request.Args.Add(literal is not null
            ? $"--NoDataValue={literal}"
            : "--NoDataValue=none");

        return null;
    }

    private async Task<(string? Literal, JobExecutionResult? Failure)> ResolveReclassifyNoDataLiteralAsync(
        ReclassifyNoDataRequest request,
        double? sourceNoData,
        CancellationToken cancellationToken)
    {
        var effectiveNoData = request.ExplicitNoData ?? sourceNoData;
        var outputType = request.DataType ?? GdalNoData.ReadBandType(request.ProbeJson, 1);
        if (effectiveNoData is { } nodata && double.IsFinite(nodata) && (outputType is null || GdalNoData.CanHold(outputType, nodata)))
        {
            return (nodata.ToString("R", CultureInfo.InvariantCulture), null);
        }

        if (sourceNoData is not { } srcNoData
            || (double.IsFinite(srcNoData) && (outputType is null || GdalNoData.CanHold(outputType, srcNoData))))
        {
            return (null, null);
        }

        var fallback = await GdalNoData.ResolveCalcFallbackNoDataAsync(
            new GdalNoData.CalcFallbackNoDataRequest
            {
                Runner = runner,
                Context = request.Context,
                Options = request.Options,
                Workspace = request.Workspace,
                InputPaths = [request.InputPath],
                DataType = request.DataType,
            },
            cancellationToken).ConfigureAwait(false);
        return fallback.Literal is null
            ? (null, JobExecutionResult.Failed(fallback.ErrorMessage ?? "Could not determine the reclassify output nodata value."))
            : (fallback.Literal, null);
    }

    private JobExecutionResult? ValidateExplicitNoData(double? explicitNoData, string? effectiveDataType, string operationId)
    {
        if (GdalNoData.ValidateExplicitNoDataForType(explicitNoData, effectiveDataType) is not { } error)
        {
            return null;
        }

        Log.InvalidInputs(logger, operationId, error);
        return JobExecutionResult.InvalidInput($"Invalid reclassify inputs: {error}");
    }

    private static bool TryParseNumber(string raw, out double value)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value) && !double.IsInfinity(value);

    private static string Literal(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static partial class Log
    {
        [LoggerMessage(9360, LogLevel.Warning,
            "GDAL reclassify executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9361, LogLevel.Warning,
            "GDAL reclassify executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
