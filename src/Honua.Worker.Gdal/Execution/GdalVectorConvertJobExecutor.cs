// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.IO.Compression;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalVectorConvertJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalVectorConvertJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "gdal.ogr2ogr";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    private static readonly FrozenDictionary<string, (string Extension, string ContentType)> SupportedFormats =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["GeoJSON"] = (".geojson", "application/geo+json"),
            ["GPKG"] = (".gpkg", "application/geopackage+sqlite3"),
            ["CSV"] = (".csv", "text/csv"),
            ["FlatGeobuf"] = (".fgb", "application/octet-stream"),
            ["ESRI Shapefile"] = (".shp", "application/octet-stream"),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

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
        await context.ReportProgressAsync(5, "Parsing conversion inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "sourceFormat", out var sourceFormat))
        {
            sourceFormat = "GeoJSON";
        }

        if (!GdalJobInputReader.TryGetInput(parameters, "targetFormat", out var targetFormat))
        {
            return JobExecutionResult.InvalidInput("Invalid conversion inputs: missing required input 'targetFormat'.");
        }

        if (!SupportedFormats.TryGetValue(targetFormat, out var targetMeta))
        {
            var supported = string.Join(", ", SupportedFormats.Keys.OrderBy(k => k, StringComparer.Ordinal));
            return JobExecutionResult.Failed(
                $"Target format '{targetFormat}' is not supported by the {HandledProcessId} executor. " +
                $"Supported: {supported}.");
        }

        if (!GdalJobInputReader.TryGetBase64Input(parameters, "source", opts.MaxArtifactBytes, out var sourceBytes, out var inputError))
        {
            Log.InvalidInputs(logger, job.OperationId, inputError);
            return JobExecutionResult.InvalidInput($"Invalid conversion inputs: {inputError}");
        }

        var sourceSpec = GdalVectorDriverAllowlist.ResolveFormat(sourceFormat);
        if (sourceSpec is null)
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid conversion inputs: source format '{sourceFormat}' is not in the supported OGR allowlist ({GdalVectorDriverAllowlist.SupportedFormatList}).");
        }

        var sourceExtension = sourceSpec.Value.Extension;

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Second segment of each call is built from sourceExtension/outputName,
            // which are always fixed literals drawn from the allowlists above
            // (never user-supplied), so neither can be rooted and silently discard workspace.
            var inputPath = Path.Join(workspace, "input" + sourceExtension);
            var outputName = "output" + targetMeta.Extension;
            var outputPath = Path.Join(workspace, outputName);

            await File.WriteAllBytesAsync(inputPath, sourceBytes, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running ogr2ogr conversion", cancellationToken).ConfigureAwait(false);

            var baseArgs = string.Equals(targetFormat, "CSV", StringComparison.OrdinalIgnoreCase)
                ? new[] { "-f", targetFormat, "-lco", "GEOMETRY=AS_WKT", outputPath, inputPath }
                : new[] { "-f", targetFormat, outputPath, inputPath };
            var args = GdalVectorDriverAllowlist.PrefixArguments(sourceSpec.Value.Drivers, baseArgs);

            await GdalCommandLog.LogCommandAsync(context, "ogr2ogr", args, workspace, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult result;
            try
            {
                using var driverScope = GdalDriverAllowlistScope.Allow(sourceSpec.Value.Drivers.Append(targetFormat));
                result = await runner.RunAsync("ogr2ogr", args, workspace, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.ToolTimedOut(logger, job.OperationId, opts.ToolTimeout);
                return JobExecutionResult.Failed($"ogr2ogr timed out after {opts.ToolTimeout}.");
            }

            if (!result.Succeeded)
            {
                Log.ToolFailed(logger, job.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
                return JobExecutionResult.Failed(
                    $"ogr2ogr exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, workspace)}");
            }

            if (!File.Exists(outputPath))
            {
                return JobExecutionResult.Failed(
                    "ogr2ogr reported success but produced no output file; verify the source dataset and target format.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "Encoding conversion artifact", cancellationToken).ConfigureAwait(false);

            var (publishPath, publishContentType) = PreparePublishArtifact(workspace, outputPath, (targetFormat, targetMeta.ContentType));
            var outputLength = new FileInfo(publishPath).Length;
            if (outputLength == 0)
            {
                return JobExecutionResult.Failed("ogr2ogr produced an empty output dataset.");
            }

            var publishError = await GdalArtifactPublisher.PublishFileAsync(
                context,
                opts,
                logger,
                job.OperationId,
                publishPath,
                publishContentType,
                "Converted artifact",
                cancellationToken).ConfigureAwait(false);
            if (publishError is not null)
            {
                return JobExecutionResult.Failed(publishError);
            }
            await context.ReportProgressAsync(100, "Conversion completed", cancellationToken).ConfigureAwait(false);

            Log.ConversionCompleted(logger, job.OperationId, targetFormat, outputLength);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    // A shapefile consists of .shp plus sidecars (.shx, .dbf, .prj, .cpg, etc.); zip them all so none are lost.
    private static (string Path, string ContentType) PreparePublishArtifact(
        string workspace,
        string outputPath,
        (string TargetFormat, string ContentType) target)
    {
        if (!string.Equals(target.TargetFormat, "ESRI Shapefile", StringComparison.OrdinalIgnoreCase))
        {
            return (outputPath, target.ContentType);
        }

        var zipPath = Path.Join(workspace, "output.zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(workspace, "output.*", SearchOption.TopDirectoryOnly)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(file, zipPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            archive.CreateEntryFromFile(file, Path.GetFileName(file));
        }

        return (zipPath, "application/zip");
    }

    private static partial class Log
    {
        [LoggerMessage(9210, LogLevel.Warning,
            "GDAL vector convert executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9211, LogLevel.Warning,
            "GDAL vector convert executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9212, LogLevel.Error,
            "GDAL vector convert executor failed job {OperationId}: ogr2ogr exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9213, LogLevel.Error,
            "GDAL vector convert executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9214, LogLevel.Warning,
            "GDAL vector convert executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);

        [LoggerMessage(9215, LogLevel.Information,
            "GDAL vector convert executor completed job {OperationId}: format={Format}, bytes={Bytes}")]
        public static partial void ConversionCompleted(ILogger logger, string operationId, string format, long bytes);
    }
}
