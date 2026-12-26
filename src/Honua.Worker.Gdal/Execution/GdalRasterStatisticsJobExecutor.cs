// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterStatisticsJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterStatisticsJobExecutor> logger) : IProcessExecutor
{
    public const string StatisticsProcessId = "raster.statistics";

    public const string HistogramProcessId = "raster.histogram";

    public static readonly IReadOnlySet<string> SupportedProcessIds =
        new HashSet<string>(StringComparer.Ordinal) { StatisticsProcessId, HistogramProcessId };

    private const string ScalarContentType = "application/json";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    public IReadOnlySet<string> ProcessIds => SupportedProcessIds;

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
        if (processId is null || !SupportedProcessIds.Contains(processId))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the raster.statistics/histogram executor.");
        }

        var isHistogram = string.Equals(processId, HistogramProcessId, StringComparison.Ordinal);

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, $"Parsing {processId} inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid {processId} inputs: {sourceError}");
        }

        if (!TryParseBands(parameters, out var bandFilter, out var bandError))
        {
            return JobExecutionResult.InvalidInput($"Invalid {processId} inputs: {bandError}");
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Second segment is a fixed relative literal filename, so it can never be
            // rooted and silently discard workspace.
            var inputPath = sourceInput.ReferencedPath ?? Path.Join(workspace, "input.tif");
            using var remoteInputScope = GdalRemoteInputScope.Trust(sourceInput.ReferencedPath);

            // Bound the DECLARED pixel footprint before gdalinfo -stats forces a
            // full-raster read, so a compressible GeoTIFF declaring enormous
            // dimensions cannot force a decompression-bomb allocation.
            if (!sourceInput.TryAdmit(opts, out var dimensionError))
            {
                Log.InvalidInputs(logger, job.OperationId, dimensionError);
                return JobExecutionResult.InvalidInput($"Invalid {processId} inputs: {dimensionError}");
            }

            var stageRequest = new RasterStageRequest
            {
                Source = sourceInput,
                InputPath = inputPath,
                Workspace = workspace,
                Options = opts,
                ProcessId = processId,
                IsHistogram = isHistogram,
                OperationId = job.OperationId,
            };
            var (infoStdout, infoFailure) = await RunAndAdmitGdalInfoAsync(stageRequest, context, cancellationToken).ConfigureAwait(false);
            if (infoFailure is not null)
            {
                return infoFailure;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "Projecting scalar artifact", cancellationToken).ConfigureAwait(false);

            string scalar;
            try
            {
                scalar = isHistogram
                    ? ProjectHistogramScalar(infoStdout!, bandFilter)
                    : ProjectStatisticsScalar(infoStdout!, bandFilter,
                        await ReadStatisticsAsync(sourceInput, inputPath, workspace, opts,
                            context, cancellationToken).ConfigureAwait(false));
            }
            catch (JsonException ex)
            {
                Log.OutputParseFailed(logger, job.OperationId, ex);
                return JobExecutionResult.Failed(
                    "gdalinfo returned output that could not be parsed as JSON.");
            }
            catch (InvalidOperationException ex)
            {
                Log.OutputProjectionFailed(logger, job.OperationId, ex);
                return JobExecutionResult.Failed("gdalinfo output did not contain the required raster statistics.");
            }

            var payload = Encoding.UTF8.GetBytes(scalar);
            if (payload.Length > opts.MaxArtifactBytes)
            {
                Log.ArtifactTooLarge(logger, job.OperationId, payload.Length, opts.MaxArtifactBytes);
                return JobExecutionResult.Failed(
                    $"Scalar artifact size {payload.Length} bytes exceeds configured " +
                    $"MaxArtifactBytes={opts.MaxArtifactBytes}.");
            }

            var artifactUri = GdalDataUri.Build(ScalarContentType, payload);
            await context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
            await context.ReportProgressAsync(100, $"{processId} completed", cancellationToken).ConfigureAwait(false);

            Log.OperationCompleted(logger, job.OperationId, processId, payload.Length);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private readonly record struct RasterStageRequest
    {
        public required GdalRasterInput Source { get; init; }
        public required string InputPath { get; init; }
        public required string Workspace { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required string ProcessId { get; init; }
        public required bool IsHistogram { get; init; }
        public required string OperationId { get; init; }
    }

    private async Task<(string? Output, JobExecutionResult? Failure)> RunAndAdmitGdalInfoAsync(
        RasterStageRequest request,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var stageFailure = await StageAndVerifyHistogramInputAsync(request, cancellationToken).ConfigureAwait(false);
        if (stageFailure is not null)
        {
            return (null, stageFailure);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(40, "Running gdalinfo", cancellationToken).ConfigureAwait(false);

        var (result, runFailure) = await RunGdalInfoCommandAsync(request, context, cancellationToken).ConfigureAwait(false);
        if (runFailure is not null)
        {
            return (null, runFailure);
        }

        var admissionFailure = VerifyMetadataOutput(request, result!.StandardOutput);
        return admissionFailure is not null ? (null, admissionFailure) : (result.StandardOutput, null);
    }

    private async Task<(GdalCommandResult? Result, JobExecutionResult? Failure)> RunGdalInfoCommandAsync(
        RasterStageRequest request,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var args = new List<string> { "-json" };
        if (request.IsHistogram)
        {
            args.Add("-stats");
            args.Add("-hist");
        }
        request.Source.AddReadPin(args);
        args.Add(request.InputPath);

        await GdalCommandLog.LogCommandAsync(context, "gdalinfo", args, request.Workspace, cancellationToken).ConfigureAwait(false);
        using var timeoutCts = new CancellationTokenSource(request.Options.ToolTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        GdalCommandResult result;
        try
        {
            using var infoScope = GdalDriverAllowlistScope.AllowRasterRead(request.Options);
            result = await GdalRasterDriverAllowlist.RunAsync(runner, "gdalinfo", args, request.Options, request.Workspace, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.ToolTimedOut(logger, request.OperationId, request.Options.ToolTimeout);
            return (null, JobExecutionResult.Failed($"gdalinfo timed out after {request.Options.ToolTimeout}."));
        }

        if (!result.Succeeded)
        {
            Log.ToolFailed(logger, request.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
            return (null, JobExecutionResult.Failed(
                $"gdalinfo exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, request.Workspace)}"));
        }

        return (result, null);
    }

    private async Task<JobExecutionResult?> StageAndVerifyHistogramInputAsync(
        RasterStageRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsHistogram)
        {
            var probe = await new RasterProbeSession(runner, request.Workspace, request.Options)
            {
                ErrorPrefix = $"Invalid {request.ProcessId} inputs",
            }.StageAndVerifyAsync(request.Source, request.InputPath, cancellationToken).ConfigureAwait(false);
            return probe.IsAdmitted ? null : probe.Failure!;
        }

        if (request.Source.InlineBytes is { } inlineBytes)
        {
            await File.WriteAllBytesAsync(request.InputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static JobExecutionResult? VerifyMetadataOutput(
        RasterStageRequest request,
        string standardOutput)
        => request.IsHistogram
            ? null
            : GdalRasterInputProbe.AdmitOpenedInput(
                request.InputPath,
                GdalRasterInputProbe.ParseAndAdmitJson(standardOutput, request.Options, $"Invalid {request.ProcessId} inputs")).Failure;

    private async Task<string> ReadStatisticsAsync(
        GdalRasterInput sourceInput, string inputPath, string workspace, GdalWorkerOptions opts,
        IJobExecutionContext context, CancellationToken cancellationToken)
    {
        const string Script = "gdal_valid_counts.py";
        var scriptPath = Path.Join(workspace, Script);
        File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", Script), scriptPath, overwrite: true);
        File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", "gdal_zonal_statistics.py"),
            Path.Join(workspace, "gdal_zonal_statistics.py"), overwrite: true);
        var args = new List<string> { scriptPath, $"--allowed-drivers={GdalRasterDriverAllowlist.FormatAllowedDriversOption(opts)}" };
        sourceInput.AddReadPin(args);
        args.Add(inputPath);
        await GdalCommandLog.LogCommandAsync(context, "python3", args, workspace, cancellationToken).ConfigureAwait(false);
        using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        GdalCommandResult result;
        try
        {
            using var statsScope = GdalDriverAllowlistScope.AllowRasterRead(opts);
            result = await runner.RunAsync("python3", args, workspace, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Exact raster statistics timed out.", ex);
        }
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"Exact raster statistics failed: {GdalErrorSanitizer.Sanitize(result.StandardError, workspace)}");
        }
        return result.StandardOutput;
    }

    private static bool TryParseBands(
        IReadOnlyDictionary<string, string> parameters,
        out HashSet<int>? bands,
        out string failure)
    {
        bands = null;
        failure = "";

        if (!GdalJobInputReader.TryGetInput(parameters, "bands", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            // 'bands' supplied but empty after splitting (e.g. ',' or ' , ,').
            // Matches the validator's empty-list rejection so the executor and
            // submit-time validation agree on the same edge case.
            failure = $"'bands' must be a comma-separated list of 1-based positive integers; got '{raw}'";
            return false;
        }
        var parsed = new HashSet<int>();
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 1)
            {
                failure = $"'bands' must be a comma-separated list of 1-based positive integers; got '{raw}'";
                return false;
            }
            parsed.Add(value);
        }

        bands = parsed;
        return true;
    }

    internal static string ProjectStatisticsScalar(string gdalinfoJson, HashSet<int>? bandFilter, string validCountsJson)
    {
        using var document = JsonDocument.Parse(gdalinfoJson);
        using var counts = JsonDocument.Parse(validCountsJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("bands", out var bandsElement) || bandsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("gdalinfo output did not include a 'bands' array.");
        }
        if (!counts.RootElement.TryGetProperty("bands", out var countBands) || countBands.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Exact raster counts did not include a 'bands' array.");
        }

        var writerOptions = new JsonWriterOptions { Indented = false };
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "raster.statistics");
            writer.WriteStartArray("bands");
            foreach (var band in bandsElement.EnumerateArray())
            {
                if (ReadBandIndex(band) is not { } bandIndex)
                {
                    continue;
                }
                if (bandFilter is not null && !bandFilter.Contains(bandIndex))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteNumber("band", bandIndex);
                if (band.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                {
                    writer.WriteString("type", typeElement.GetString());
                }
                var countBand = countBands.EnumerateArray()
                    .Single(b => ReadBandIndex(b) == bandIndex);
                if (!countBand.TryGetProperty("validCount", out var countElement)
                    || countElement.ValueKind != JsonValueKind.Number
                    || !countElement.TryGetInt64(out var count) || count < 0)
                {
                    throw new InvalidOperationException("Exact raster count did not include a valid count for every band.");
                }
                writer.WriteNumber("validCount", count);
                if (band.TryGetProperty("noDataValue", out var noData))
                {
                    writer.WritePropertyName("noDataValue");
                    noData.WriteTo(writer);
                }
                else
                {
                    writer.WriteNull("noDataValue");
                }
                WriteStatistic(countBand, "minimum", "min", count, writer);
                WriteStatistic(countBand, "maximum", "max", count, writer);
                WriteStatistic(countBand, "mean", "mean", count, writer);
                WriteStatistic(countBand, "stdDev", "stddev", count, writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string ProjectHistogramScalar(string gdalinfoJson, HashSet<int>? bandFilter)
    {
        using var document = JsonDocument.Parse(gdalinfoJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("bands", out var bandsElement) || bandsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("gdalinfo output did not include a 'bands' array.");
        }

        var writerOptions = new JsonWriterOptions { Indented = false };
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "raster.histogram");
            // gdalinfo -hist is fixed-bucket and exposes no rebucketing switch;
            // record the actual bucket count so callers do not assume the
            // catalog can drive bin granularity.
            writer.WriteString("bucketSource", "gdalinfo -hist (fixed bucketing)");
            writer.WriteStartArray("bands");
            foreach (var band in bandsElement.EnumerateArray())
            {
                if (ReadBandIndex(band) is not { } bandIndex)
                {
                    continue;
                }
                if (bandFilter is not null && !bandFilter.Contains(bandIndex))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteNumber("band", bandIndex);
                if (band.TryGetProperty("histogram", out var histogramElement)
                    && histogramElement.ValueKind == JsonValueKind.Object)
                {
                    CopyNumberProperty(histogramElement, "min", "min", writer);
                    CopyNumberProperty(histogramElement, "max", "max", writer);
                    if (histogramElement.TryGetProperty("buckets", out var bucketsElement)
                        && bucketsElement.ValueKind == JsonValueKind.Array)
                    {
                        writer.WritePropertyName("buckets");
                        bucketsElement.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static int? ReadBandIndex(JsonElement band)
        => band.TryGetProperty("band", out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out var bandIndex)
            ? bandIndex
            : null;

    private static void WriteStatistic(JsonElement band, string displayName,
        string targetName, long count, Utf8JsonWriter writer)
    {
        if (count == 0)
        {
            writer.WriteNull(targetName);
            return;
        }
        CopyNumberProperty(band, displayName, targetName, writer);
    }

    private static void CopyNumberProperty(JsonElement source, string sourceName, string targetName, Utf8JsonWriter writer)
    {
        if (!source.TryGetProperty(sourceName, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return;
        }

        if (element.TryGetDouble(out var d) && double.IsFinite(d))
        {
            writer.WriteNumber(targetName, d);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9280, LogLevel.Warning,
            "GDAL raster statistics executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9281, LogLevel.Warning,
            "GDAL raster statistics executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9282, LogLevel.Error,
            "GDAL raster statistics executor failed job {OperationId}: gdalinfo exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9283, LogLevel.Error,
            "GDAL raster statistics executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9284, LogLevel.Warning,
            "GDAL raster statistics executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);

        [LoggerMessage(9285, LogLevel.Information,
            "GDAL raster statistics executor completed job {OperationId}: process={ProcessId}, bytes={Bytes}")]
        public static partial void OperationCompleted(ILogger logger, string operationId, string processId, long bytes);

        [LoggerMessage(9286, LogLevel.Warning,
            "GDAL raster statistics executor could not parse gdalinfo JSON for job {OperationId}")]
        public static partial void OutputParseFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9287, LogLevel.Warning,
            "GDAL raster statistics executor could not project scalar statistics for job {OperationId}")]
        public static partial void OutputProjectionFailed(ILogger logger, string operationId, Exception exception);
    }
}
