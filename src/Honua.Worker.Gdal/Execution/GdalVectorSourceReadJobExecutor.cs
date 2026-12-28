// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.IO.Compression;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalVectorSourceReadJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalVectorSourceReadJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "source.ogr";

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    private const string GeoJsonContentType = "application/geo+json";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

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
        await context.ReportProgressAsync(5, "Parsing source inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetInput(parameters, "sourceFormat", out var sourceFormat)
            || string.IsNullOrWhiteSpace(sourceFormat))
        {
            sourceFormat = "GeoJSON";
        }

        if (!GdalJobInputReader.TryGetBase64Input(parameters, "source", opts.MaxArtifactBytes, out var sourceBytes, out var inputError))
        {
            Log.InvalidInputs(logger, job.OperationId, inputError);
            return JobExecutionResult.InvalidInput($"Invalid source inputs: {inputError}");
        }

        GdalJobInputReader.TryGetInput(parameters, "layerName", out var layerName);
        if (!string.IsNullOrEmpty(layerName)
            && (string.IsNullOrWhiteSpace(layerName) || layerName.Length > 1024
                || layerName.StartsWith('-') || layerName.Any(char.IsControl)))
        {
            return JobExecutionResult.InvalidInput("Invalid source inputs: layerName must be a nonempty layer name, not a command option.");
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            var stageRequest = new SourceStageRequest
            {
                SourceBytes = sourceBytes,
                Workspace = workspace,
                SourceFormat = sourceFormat,
                Options = opts,
            };
            var staged = await StageSourceDatasetAsync(stageRequest, cancellationToken).ConfigureAwait(false);
            if (staged.Failure is not null)
            {
                Log.InvalidInputs(logger, job.OperationId, staged.Failure);
                return JobExecutionResult.Failed(staged.Failure);
            }

            // Second segment is a fixed relative literal filename, so it can never be
            // rooted and silently discard workspace.
            var outputPath = Path.Join(workspace, "output.geojson");

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running ogr2ogr source canonicalization", cancellationToken).ConfigureAwait(false);

            var baseArgs = new List<string> { "-f", "GeoJSON", outputPath, staged.DatasetPath };
            if (!string.IsNullOrEmpty(layerName))
            {
                // One argv token selects exactly one source layer, including names with spaces.
                baseArgs.Add(layerName);
            }

            var args = GdalVectorDriverAllowlist.PrefixArguments(staged.InputDrivers, baseArgs);

            using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult result;
            try
            {
                using var driverScope = GdalDriverAllowlistScope.Allow(staged.InputDrivers.Append("GeoJSON"));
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
                    "ogr2ogr reported success but produced no FeatureCollection; verify the source dataset and format hint.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "Encoding source artifact", cancellationToken).ConfigureAwait(false);

            var bounded = await GdalArtifactPublisher.ReadBoundedPayloadAsync(
                outputPath, opts.MaxArtifactBytes, cancellationToken).ConfigureAwait(false);
            if (bounded.ExceededLimit)
            {
                Log.ArtifactTooLarge(logger, job.OperationId, bounded.Length, opts.MaxArtifactBytes);
                return JobExecutionResult.Failed(
                    $"Source FeatureCollection size {bounded.Length.ToString(CultureInfo.InvariantCulture)} bytes exceeds configured " +
                    $"MaxArtifactBytes={opts.MaxArtifactBytes.ToString(CultureInfo.InvariantCulture)}.");
            }

            if (bounded.Payload is not { Length: > 0 } outputBytes)
            {
                return JobExecutionResult.Failed("ogr2ogr produced an empty FeatureCollection.");
            }

            var artifactUri = GdalDataUri.Build(GeoJsonContentType, outputBytes);
            await context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
            await context.ReportProgressAsync(100, "Source read completed", cancellationToken).ConfigureAwait(false);

            Log.SourceReadCompleted(logger, job.OperationId, sourceFormat, outputBytes.Length);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private readonly record struct SourceStageRequest
    {
        public required byte[] SourceBytes { get; init; }

        public required string Workspace { get; init; }

        public required string SourceFormat { get; init; }

        public required GdalWorkerOptions Options { get; init; }
    }

    private readonly record struct StagedSourceDataset(
        string DatasetPath,
        IReadOnlyList<string> InputDrivers,
        string? Failure);

    private static async Task<StagedSourceDataset> StageSourceDatasetAsync(
        SourceStageRequest request,
        CancellationToken cancellationToken)
    {
        if (IsZipArchive(request.SourceBytes))
        {
            return await StageZipSourceAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var format = GdalVectorDriverAllowlist.ResolveFormat(request.SourceFormat);
        if (format is null)
        {
            return new StagedSourceDataset(
                string.Empty,
                [],
                $"Invalid source inputs: source format '{request.SourceFormat}' is not in the supported OGR allowlist ({GdalVectorDriverAllowlist.SupportedFormatList}).");
        }

        var path = Path.Join(request.Workspace, "input" + format.Value.Extension);
        await File.WriteAllBytesAsync(path, request.SourceBytes, cancellationToken).ConfigureAwait(false);
        return new StagedSourceDataset(path, format.Value.Drivers, Failure: null);
    }

    private static async Task<StagedSourceDataset> StageZipSourceAsync(
        SourceStageRequest request,
        CancellationToken cancellationToken)
    {
        var extracted = await ExtractZipSourceAsync(request, cancellationToken).ConfigureAwait(false);
        if (extracted.Failure is not null)
        {
            return new StagedSourceDataset(string.Empty, [], $"Invalid source inputs: {extracted.Failure}");
        }

        if (extracted.DatasetPath.Length == 0)
        {
            return new StagedSourceDataset(
                string.Empty,
                [],
                "Source ZIP archive did not contain a recognizable OGR dataset (.shp/.gdb/.gml/...).");
        }

        var drivers = GdalVectorDriverAllowlist.ResolveDriversForPath(extracted.DatasetPath);
        if (drivers.Count == 0)
        {
            return new StagedSourceDataset(
                string.Empty,
                [],
                "Source ZIP archive did not contain an allowlisted OGR dataset format.");
        }

        return new StagedSourceDataset(extracted.DatasetPath, drivers, Failure: null);
    }

    // ZIP local-file-header magic: 'P' 'K' 0x03 0x04.
    private static bool IsZipArchive(byte[] bytes)
        => bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04;

    private static async Task<string?> RefuseUntrustedArchiveFilesAsync(
        string dataset, string extractRoot, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(extractRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ShouldScanExtractedFile(file, dataset))
            {
                continue;
            }

            var reason = await GdalUntrustedFileScanner.ScanFileAsync(file, cancellationToken).ConfigureAwait(false);
            if (reason is not null)
            {
                return "Archive entry '" + Path.GetRelativePath(extractRoot, file) + "' is refused: " + reason + ".";
            }
        }

        return null;
    }

    private static bool ShouldScanExtractedFile(string file, string dataset)
        => string.Equals(file, dataset, StringComparison.Ordinal)
            || IsInsideDirectory(file, dataset)
            || !string.Equals(Path.GetExtension(file), ".qgs", StringComparison.OrdinalIgnoreCase);

    private static bool IsInsideDirectory(string file, string directory)
    {
        if (directory.Length == 0 || !Directory.Exists(directory))
        {
            return false;
        }

        var prefix = directory.EndsWith(Path.DirectorySeparatorChar)
            ? directory
            : directory + Path.DirectorySeparatorChar;
        return file.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string DiscoverDataset(string extractRoot, string sourceFormat)
    {
        var gdb = Directory
            .EnumerateDirectories(extractRoot, "*.gdb", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (gdb is not null)
        {
            return gdb;
        }

        var preferred = GdalVectorDriverAllowlist.ResolveFormat(sourceFormat)?.Extension;
        var candidates = new[] { preferred, ".shp", ".gml", ".kml", ".gpkg", ".fgb", ".tab", ".geojson", ".json" }
            .Where(e => e is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return candidates
            .Select(candidate => Directory
                .EnumerateFiles(extractRoot, "*" + candidate, SearchOption.AllDirectories)
                .FirstOrDefault())
            .FirstOrDefault(match => match is not null) ?? string.Empty;
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry)
        => string.IsNullOrEmpty(entry.Name)
            || entry.FullName.EndsWith('/')
            || entry.FullName.EndsWith('\\');

    private static EntryDestinationResult ResolveEntryDestination(string fullName, ZipExtractionTarget target)
    {
        if (IsInvalidEntryName(fullName))
        {
            return new EntryDestinationResult(string.Empty, "Archive contains invalid entry name.");
        }

        string destination;
        try
        {
            destination = Path.GetFullPath(Path.Join(target.ExtractRoot, fullName));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return new EntryDestinationResult(string.Empty, "Archive contains path traversal.");
        }

        return destination.StartsWith(target.FullExtractRoot, StringComparison.Ordinal)
            ? new EntryDestinationResult(destination, Failure: null)
            : new EntryDestinationResult(string.Empty, "Archive contains path traversal.");
    }

    private static bool IsInvalidEntryName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName) || fullName[0] is '/' or '\\' || fullName.Contains(':'))
        {
            return true;
        }

        var parts = fullName.Split(['/', '\\']);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 ? i != parts.Length - 1 : part is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    private static partial class Log
    {
        [LoggerMessage(9250, LogLevel.Warning,
            "GDAL source read executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9251, LogLevel.Warning,
            "GDAL source read executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9252, LogLevel.Error,
            "GDAL source read executor failed job {OperationId}: ogr2ogr exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9253, LogLevel.Error,
            "GDAL source read executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9254, LogLevel.Warning,
            "GDAL source read executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);

        [LoggerMessage(9255, LogLevel.Information,
            "GDAL source read executor completed job {OperationId}: sourceFormat={SourceFormat}, bytes={Bytes}")]
        public static partial void SourceReadCompleted(ILogger logger, string operationId, string sourceFormat, long bytes);
    }
}
