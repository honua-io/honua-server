// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Raster.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterIngestJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterIngestJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = StagedRasterImportConstants.ProcessId;

    private const string CogContentType = "image/tiff; application=geotiff";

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

        var processId = GdalJobInputReader.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(processId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed($"Process id '{processId ?? "<none>"}' is not handled by {HandledProcessId}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Validating staged raster ingest inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;
        var parsed = ParseIngestInputs(job.Spec.Parameters, opts);
        if (parsed.Error is not null)
        {
            Log.InvalidInputs(logger, job.OperationId, parsed.Error);
            return JobExecutionResult.InvalidInput($"Invalid raster ingest inputs: {parsed.Error}");
        }

        return await ExecuteInScratchWorkspaceAsync(
            new IngestExecutionRequest { Job = job, Context = context, Options = opts, Inputs = parsed.Inputs! },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobExecutionResult> ExecuteInScratchWorkspaceAsync(
        IngestExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var workspace = GdalScratch.CreateWorkspace(request.Options.ScratchRoot, request.Job.OperationId);
        try
        {
            return await RunIngestPipelineAsync(new IngestRunContext
            {
                Job = request.Job,
                Context = request.Context,
                Options = request.Options,
                Inputs = request.Inputs,
                Workspace = workspace,
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private async Task<JobExecutionResult> RunIngestPipelineAsync(
        IngestRunContext run,
        CancellationToken cancellationToken)
    {
        var inputPath = run.Inputs.Source.ReferencedPath ?? Path.Join(run.Workspace, "input.tif");
        using var remoteInputScope = GdalRemoteInputScope.Trust(run.Inputs.Source.ReferencedPath);
        var outputPath = Path.Join(run.Workspace, "normalized.cog.tif");

        if (await AdmitAndProbeInputAsync(run, inputPath, cancellationToken).ConfigureAwait(false) is { } admitFailure)
        {
            return admitFailure;
        }

        await run.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
        await run.Context.ReportProgressAsync(35, "Normalizing raster and building overviews", cancellationToken).ConfigureAwait(false);

        if (await RunNormalizeTranslateAsync(run, (inputPath, outputPath), cancellationToken).ConfigureAwait(false) is { } translateFailure)
        {
            return translateFailure;
        }

        return await PublishNormalizedOutputAsync(run, outputPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobExecutionResult?> AdmitAndProbeInputAsync(
        IngestRunContext run,
        string inputPath,
        CancellationToken cancellationToken)
    {
        if (!run.Inputs.Source.TryAdmit(run.Options, out var dimensionError))
        {
            return JobExecutionResult.InvalidInput($"Invalid raster ingest input: {dimensionError}");
        }

        if ((!string.IsNullOrWhiteSpace(run.Inputs.WorldFileContent) || !string.IsNullOrWhiteSpace(run.Inputs.PrjFileContent))
            && inputPath.StartsWith("/vsi", StringComparison.OrdinalIgnoreCase))
        {
            const string sidecarReason = "sidecar files cannot be attached to remote '/vsi*' raster sources.";
            Log.InvalidInputs(logger, run.Job.OperationId, sidecarReason);
            return JobExecutionResult.InvalidInput($"Invalid raster ingest inputs: {sidecarReason}");
        }

        await WriteSidecarsIfPresentAsync(inputPath, run.Inputs, cancellationToken).ConfigureAwait(false);
        var probe = await new RasterProbeSession(runner, run.Workspace, run.Options) { ErrorPrefix = "Invalid raster ingest inputs" }
            .StageAndVerifyAsync(run.Inputs.Source, inputPath, cancellationToken).ConfigureAwait(false);
        if (!probe.IsAdmitted)
        {
            return probe.Failure!;
        }

        if (ValidateProbeMetadata(probe.RawJson, run.Inputs) is { } metadataError)
        {
            Log.InvalidInputs(logger, run.Job.OperationId, metadataError);
            return JobExecutionResult.InvalidInput($"Invalid raster ingest inputs: {metadataError}");
        }

        return null;
    }

    private async Task<JobExecutionResult?> RunNormalizeTranslateAsync(
        IngestRunContext run,
        (string InputPath, string OutputPath) paths,
        CancellationToken cancellationToken)
    {
        var args = BuildNormalizeArgs(run.Inputs, paths);
        await GdalCommandLog.LogCommandAsync(run.Context, "gdal_translate", args, run.Workspace, cancellationToken)
            .ConfigureAwait(false);

        using var timeoutCts = new CancellationTokenSource(run.Options.ToolTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        GdalCommandResult result;
        try
        {
            using var driverScope = GdalDriverAllowlistScope.AllowRasterTool(run.Options, "COG");
            result = await GdalRasterDriverAllowlist
                .RunAsync(runner, "gdal_translate", args, run.Options, run.Workspace, linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.ToolTimedOut(logger, run.Job.OperationId, run.Options.ToolTimeout);
            return JobExecutionResult.Failed($"gdal_translate timed out after {run.Options.ToolTimeout}.");
        }

        if (!result.Succeeded)
        {
            Log.ToolFailed(logger, run.Job.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
            return JobExecutionResult.Failed(
                $"gdal_translate exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, run.Workspace)}");
        }

        if (!File.Exists(paths.OutputPath) || new FileInfo(paths.OutputPath).Length == 0)
        {
            return JobExecutionResult.Failed("gdal_translate reported success but produced no normalized COG output.");
        }

        return null;
    }

    private async Task<JobExecutionResult> PublishNormalizedOutputAsync(
        IngestRunContext run,
        string outputPath,
        CancellationToken cancellationToken)
    {
        await run.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
        await run.Context.ReportProgressAsync(80, "Publishing normalized staged COG artifact", cancellationToken)
            .ConfigureAwait(false);

        var outputLength = new FileInfo(outputPath).Length;
        var publishError = await GdalArtifactPublisher.PublishFileAsync(
            run.Context, run.Options, logger, run.Job.OperationId, outputPath, CogContentType,
            "Normalized raster", cancellationToken).ConfigureAwait(false);
        if (publishError is not null)
        {
            return JobExecutionResult.Failed(publishError);
        }

        await run.Context.ReportProgressAsync(100, "Staged raster normalization completed", cancellationToken)
            .ConfigureAwait(false);
        Log.IngestCompleted(logger, run.Job.OperationId, outputLength);
        return JobExecutionResult.Succeeded();
    }

    private static List<string> BuildNormalizeArgs(IngestInputs inputs, (string InputPath, string OutputPath) paths)
    {
        var args = new List<string>
        {
            "-of", "COG",
            "-co", "BLOCKSIZE=256",
            "-co", "COMPRESS=DEFLATE",
            "-co", "OVERVIEWS=AUTO",
            "-co", "RESAMPLING=NEAREST",
        };
        if (inputs.Srid is { } srid)
        {
            args.Add("-a_srs");
            args.Add($"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}");
        }

        if (inputs.NoData is { } noData)
        {
            args.Add("-a_nodata");
            args.Add(noData.ToString("R", CultureInfo.InvariantCulture));
        }

        inputs.Source.AddReadPin(args);
        args.Add(paths.InputPath);
        args.Add(paths.OutputPath);
        return args;
    }

    private static async Task WriteSidecarsIfPresentAsync(
        string inputPath,
        IngestInputs inputs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(inputs.WorldFileContent) && string.IsNullOrWhiteSpace(inputs.PrjFileContent))
        {
            return;
        }

        if (inputs.WorldFileContent is not null)
        {
            var worldExt = Path.GetExtension(inputPath).ToLowerInvariant() switch
            {
                ".png" => ".pgw",
                ".jpg" or ".jpeg" => ".jgw",
                _ => ".tfw",
            };
            await File.WriteAllTextAsync(Path.ChangeExtension(inputPath, worldExt), inputs.WorldFileContent, cancellationToken)
                .ConfigureAwait(false);
        }

        if (inputs.PrjFileContent is not null)
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(inputPath, ".prj"), inputs.PrjFileContent, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class IngestExecutionRequest
    {
        public required ExecutionJobRecord Job { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required IngestInputs Inputs { get; init; }
    }

    private sealed class IngestInputs
    {
        public required GdalRasterInput Source { get; init; }
        public int? Srid { get; init; }
        public double? NoData { get; init; }
        public string? WorldFileContent { get; init; }
        public string? PrjFileContent { get; init; }
    }

    private sealed class IngestRunContext
    {
        public required ExecutionJobRecord Job { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required IngestInputs Inputs { get; init; }
        public required string Workspace { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(9600, LogLevel.Warning,
            "GDAL raster ingest executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9601, LogLevel.Warning,
            "GDAL raster ingest executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9602, LogLevel.Error,
            "GDAL raster ingest executor failed job {OperationId}: gdal_translate exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9603, LogLevel.Error,
            "GDAL raster ingest executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9604, LogLevel.Information,
            "GDAL raster ingest executor completed job {OperationId}: bytes={Bytes}")]
        public static partial void IngestCompleted(ILogger logger, string operationId, long bytes);
    }
}
