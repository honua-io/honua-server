// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Services;
using Honua.Io.Export.Writers;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Io.Export;

internal sealed class ExportJobExecutor(
    IUniversalProgressStore progressStore,
    IServiceScopeFactory scopeFactory,
    ILogger<ExportJobExecutor> logger) : IJobExecutor
{
    internal const string ExportFailureMessage = "Export failed.";
    internal const string GeoJsonCrsUnsupportedMessage =
        "Background GeoJSON exports support WGS 84 (EPSG:4326) only. Omit outSR, request outSR=4326, or use gpkg or geoparquet for projected exports.";
    private const string ExportingPhase = "Exporting features";
    private static readonly TimeSpan AdmissionRetryDelay = TimeSpan.FromMilliseconds(10);

    public ExecutionJobKind Kind => ExecutionJobKind.Export;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var request = ExportJobService.ReadRequest(job);
        if (request is null)
        {
            return NotRetryable("Export request is missing or unreadable.");
        }

        if (job.Audit.SubmitterSecurityContext is null)
        {
            return NotRetryable("Export request has no captured submitter identity.");
        }

        request = request with
        {
            Submitter = job.Audit.SubmitterSecurityContext,
            Query = request.Query with { StatementBudget = ReadBudget(job) }
        };

        var start = await StartProcessingAsync(new ExportAdmission(job, request, context), cancellationToken).ConfigureAwait(false);
        return start switch
        {
            { Progress: null } => NotRetryable("Export progress is no longer active."),
            _ => await ExportAsync(new ExportRun(request, start.Progress, context), cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<ExportStart> StartProcessingAsync(ExportAdmission attempt, CancellationToken cancellationToken)
    {
        var (job, request, context) = attempt;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = await progressStore.GetProgressAsync<ExportProgress>(request.JobId, cancellationToken).ConfigureAwait(false);
            await context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
            if (existing?.Status == OperationStatus.Cancelled && job.CancellationRequestedAt.HasValue)
            {
                throw new OperationCanceledException("The export was cancelled before it started.");
            }

            var processing = Fresh(request);
            var admission = await progressStore.TryReplaceProgressAsync(
                    new OperationProgressWrite(request.JobId, processing, ExportJobService.Retention),
                    existing,
                    cancellationToken)
                .ConfigureAwait(false);
            if (admission.Outcome == ProgressCompareAndSetOutcome.Updated)
            {
                return new ExportStart(processing);
            }

            if (admission.CurrentProgress?.Status == OperationStatus.Cancelled)
            {
                throw new OperationCanceledException("The export was cancelled before it started.");
            }

            // A retired attempt may write after its lease check; the current owner retries admission.
            await Task.Delay(AdmissionRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ExportProgress Fresh(ExportJob request)
        => ExportProgress.CreateInitial(request.JobId, request.Format, request.ServiceName, request.ServiceLayerIndex, request.TotalFeatures)
            with
        { Status = OperationStatus.Processing, CurrentPhase = ExportingPhase };

    private async Task<JobExecutionResult> ExportAsync(ExportRun run, CancellationToken cancellationToken)
    {
        ExportScratch.Create(run.ScratchDir);
        using var activity = StartActivity(run.Request);
        await using var scope = scopeFactory.CreateAsyncScope();
        var cloudStorage = scope.ServiceProvider.GetRequiredService<ICloudFileStorage>();
        try
        {
            var result = await WriteUploadAndCompleteAsync(run, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
            activity?.SetStatus(run.Completed ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            return result;
        }
        // A provider can surface cancellation as its own exception; the worker decides cancellation from OCE.
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The export was cancelled while it ran.", ex, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            ExportLog.AsyncExportFailed(logger, run.Request.JobId, ex);
            return NotRetryable(FailureReason(ex));
        }
        finally
        {
            await CleanUpAsync(run, cloudStorage).ConfigureAwait(false);
        }
    }

    private async Task<JobExecutionResult> WriteUploadAndCompleteAsync(
        ExportRun run,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var request = run.Request;
        var output = await WriteToFileAsync(run, services, cancellationToken)
            .ConfigureAwait(false);
        await UploadAsync(new ExportUpload(run, output), services.GetRequiredService<ICloudFileStorage>(), cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (run.UploadedFileId is not null
            && !await run.Context.TryPublishArtifactAsync(run.UploadedFileId, cancellationToken).ConfigureAwait(false))
        {
            throw new OperationCanceledException("The export attempt can no longer publish its result.");
        }

        var done = CompletedProgress(run, output);

        // Cancellation and replacement attempts must both win over this attempt's completion.
        var completion = await progressStore.TryReplaceProgressAsync(
                new OperationProgressWrite(request.JobId, done, ExportJobService.Retention),
                run.Processing,
                cancellationToken)
            .ConfigureAwait(false);
        if (completion.Outcome != ProgressCompareAndSetOutcome.Updated)
        {
            return completion.CurrentProgress?.Status == OperationStatus.Cancelled
                ? throw new OperationCanceledException("The export was cancelled while it ran.")
                : NotRetryable("Export progress is no longer active.");
        }

        run.Completed = true;
        Activity.Current?.SetTag("export.output_size_bytes", done.OutputSizeBytes);
        ExportLog.AsyncExportCompleted(logger, request.JobId, request.TotalFeatures, done.OutputSizeBytes);
        return JobExecutionResult.Succeeded(output.Warnings);
    }

    private static ExportProgress CompletedProgress(ExportRun run, ExportFileResult output)
        => run.Processing with
        {
            Status = OperationStatus.Completed,
            ProcessedFeatures = output.WrittenCount,
            Warnings = output.Warnings,
            OutputSizeBytes = new FileInfo(output.Path).Length,
            ArtifactFileId = run.UploadedFileId,
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Export completed"
        };

    private static async Task UploadAsync(
        ExportUpload upload,
        ICloudFileStorage cloudStorage,
        CancellationToken cancellationToken)
    {
        var (run, output) = upload;
        await using (var fileStream = File.OpenRead(output.Path))
        {
            var uploadResult = await cloudStorage.UploadAsync(new FileUploadRequest
            {
                TenantId = run.Request.Submitter?.TenantId,
                Content = fileStream,
                FileName = Path.GetFileName(output.Path),
                ContentType = GetContentType(run.Request.Format),
                Folder = "exports",
                TimeToLive = ExportJobService.Retention,
                Metadata = BuildArtifactMetadata(run.Request)
            }, cancellationToken).ConfigureAwait(false);
            if (!uploadResult.Success || uploadResult.File is null || string.IsNullOrWhiteSpace(uploadResult.File.FileId))
            {
                var detail = string.IsNullOrWhiteSpace(uploadResult.ErrorMessage)
                    ? "Storage upload returned failure."
                    : uploadResult.ErrorMessage;
                throw new IOException($"Failed to upload export artifact: {detail}");
            }
            run.UploadedFileId = uploadResult.File.FileId;
        }
    }

    private async Task CleanUpAsync(ExportRun run, ICloudFileStorage cloudStorage)
    {
        if (!run.Completed && run.UploadedFileId is not null)
        {
            await DeleteArtifactBestEffortAsync(cloudStorage, run.Request.JobId, run.UploadedFileId).ConfigureAwait(false);
        }

        try
        {
            Directory.Delete(run.ScratchDir, recursive: true);
        }
        catch (Exception cleanupEx) when (cleanupEx is not OutOfMemoryException)
        {
            // Cleanup failure must not fail the export job itself; log and continue.
            ExportJobServiceLog.ScratchDirCleanupFailed(logger, run.Request.JobId, run.ScratchDir, cleanupEx);
        }
    }

    private static Activity? StartActivity(ExportJob request)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity("Export.ProcessQueuedJob");
        activity?.SetTag("export.job_id", request.JobId);
        activity?.SetTag("export.format", request.Format);
        activity?.SetTag("export.service_name", request.ServiceName);
        activity?.SetTag("export.storage_layer_id", request.StorageLayerId);
        activity?.SetTag("export.total_features", request.TotalFeatures);
        return activity;
    }

    private static string FailureReason(Exception exception) => exception switch
    {
        GeoParquetLimitExceededException { Breach: { } breach } =>
            $"The export exceeds the GeoParquet limit Limits:GeoParquet:{breach.Setting} " +
            $"({breach.Bytes.ToString(CultureInfo.InvariantCulture)} bytes). Narrow the export or raise the limit.",
        GeoParquetLimitExceededException => GeoParquetLimitExceededException.ClientMessage,
        ShapefileExportRefusedException refused => refused.Message,
        GeoJsonCrsUnsupportedException unsupported => unsupported.Message,
        _ => ExportFailureMessage
    };

    private sealed class GeoJsonCrsUnsupportedException(string message) : InvalidOperationException(message);

    private static ImmutableDictionary<string, string> BuildArtifactMetadata(ExportJob request)
        => BuiltInExportFormats.Resolve(request.Format) == BuiltInExportFormat.GeoJson
            ? ImmutableDictionary<string, string>.Empty.Add(
                "content-crs",
                GeoParquetFeatureWriter.FormatContentCrsHeader(request.OutputSrid))
            : ImmutableDictionary<string, string>.Empty;

    private static TimeSpan ReadBudget(ExecutionJobRecord job)
        => (job.TimeoutPolicy ?? JobTimeoutPolicy.Default).MaxDuration;

    private static JobExecutionResult NotRetryable(string message)
        => JobExecutionResult.Failed(message) with
        { IsRetryable = false };

    private async Task<ExportFileResult> WriteToFileAsync(
        ExportRun run,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var job = run.Request;
        var source = await ExportLayerReader.ResolveJobSourceAsync(services, job, cancellationToken).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.Push(source.Publication);
        var features = ExportObjectIds.Fill(
            source.Stream.StreamFeaturesAsync(job.StorageLayerId, job.Query, cancellationToken), job.ObjectIdFieldName);
        var crsRegistry = services.GetRequiredService<ICrsRegistry>();
        var crs = await crsRegistry.ResolveBySridAsync(job.OutputSrid, cancellationToken).ConfigureAwait(false);
        var srsName = crs.HasValue ? $"EPSG:{job.OutputSrid}" : null;
        var srsWkt = crs?.Wkt;

        var basePath = ExportBasePath(run);

        switch (BuiltInExportFormats.Resolve(job.Format))
        {
            case BuiltInExportFormat.Csv:
                {
                    await using var stream = File.Create($"{basePath}.csv");
                    var writtenCount = await CsvExportWriter.WriteAsync(stream, features, job.Fields, cancellationToken).ConfigureAwait(false);
                    return new ExportFileResult($"{basePath}.csv", writtenCount, []);
                }
            case BuiltInExportFormat.GeoJson:
                {
                    if (job.OutputSrid != SpatialReference.WGS84.Wkid)
                    {
                        throw new GeoJsonCrsUnsupportedException(GeoJsonCrsUnsupportedMessage);
                    }

                    await using var stream = File.Create($"{basePath}.geojson");
                    var writtenCount = await GeoJsonExportWriter.WriteAsync(
                        new GeoJsonExportWriteRequest(stream, features, job.Fields),
                        cancellationToken).ConfigureAwait(false);
                    return new ExportFileResult($"{basePath}.geojson", writtenCount, []);
                }
            case BuiltInExportFormat.Shapefile:
                {
                    await using var stream = File.Create($"{basePath}.zip");
                    var result = await ShapefileExportWriter.WriteAsync(
                        stream, features, job.Fields, job.GeometryType, srsWkt, logger, cancellationToken).ConfigureAwait(false);
                    return new ExportFileResult($"{basePath}.zip", result.WrittenCount, result.Warnings);
                }
            case BuiltInExportFormat.GeoPackage:
                {
                    var written = await GeoPackageExportWriter.WriteAsync(
                        $"{basePath}.gpkg", features, job.Fields, job.GeometryType, job.OutputSrid, srsName, srsWkt, cancellationToken).ConfigureAwait(false);
                    written.OutOfRange.LogIfAny(logger, "GeoPackage");
                    return new ExportFileResult($"{basePath}.gpkg", written.WrittenCount, []);
                }
            case BuiltInExportFormat.GeoParquet:
                {
                    var limits = services.GetService<IOptions<LimitsOptions>>()?.Value ?? new LimitsOptions();
                    var writtenCount = await GeoParquetExportWriter.WriteAsync(
                        $"{basePath}.parquet",
                        features,
                        new GeoParquetExportRequest
                        {
                            LayerName = job.LayerName,
                            Fields = job.Fields,
                            GeometryType = job.GeometryType,
                            OutputSrid = job.OutputSrid,
                            SourceSpatial = job.GeoParquetSpatial,
                            HasGeodesicGeometry = job.HasGeodesicGeometry,
                            Limits = limits,
                            Logger = logger,
                            Target = GeoParquetExportTarget.StoredArtifact,
                            Version = BuiltInExportFormats.GeoParquetVersion(job.Format)
                        },
                        cancellationToken).ConfigureAwait(false);
                    return new ExportFileResult($"{basePath}.parquet", writtenCount, []);
                }
            default:
                throw new InvalidOperationException($"Unsupported export format: {job.Format}");
        }
    }

    private static string ExportBasePath(ExportRun run)
    {
        // Sanitizing path separators and traversal segments keeps output inside this attempt's directory.
        return Path.Join(run.ScratchDir, ExportEndpoints.SanitizeExportFilename(run.Request.ServiceName, run.Request.LayerName));
    }

    private async Task DeleteArtifactBestEffortAsync(ICloudFileStorage storage, string jobId, string fileId)
    {
        try
        {
            await storage.DeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Cloud cleanup must not replace the outcome the worker is about to record.
            ExportJobServiceLog.ArtifactCleanupFailed(logger, jobId, fileId, ex);
        }
    }

    private static string GetContentType(string format) => format.ToLowerInvariant() switch
    {
        "csv" => "text/csv",
        "geojson" => GeoJsonOutputFormat.Instance.MediaType,
        "shapefile" => "application/zip",
        "gpkg" => "application/geopackage+sqlite3",
        "geoparquet" or "parquet" or BuiltInExportFormats.GeoParquet11Token => GeoParquetFeatureWriter.ContentType,
        _ => "application/octet-stream"
    };

    private sealed record ExportAdmission(ExecutionJobRecord Job, ExportJob Request, IJobExecutionContext Context);

    private sealed record ExportStart(ExportProgress? Progress);

    private sealed record ExportFileResult(string Path, int WrittenCount, IReadOnlyList<string> Warnings);

    // One export attempt: the request, its Processing progress, its scratch directory, and the upload
    // it may have to retract.
    private sealed record ExportUpload(ExportRun Run, ExportFileResult Output);

    private sealed class ExportRun(ExportJob request, ExportProgress processing, IJobExecutionContext context)
    {
        public IJobExecutionContext Context { get; } = context;

        public ExportJob Request { get; } = request;

        public ExportProgress Processing { get; } = processing;

        public string ScratchDir { get; } = Path.Join(Path.GetTempPath(), "honua-export", $"{request.JobId}-{Guid.NewGuid():N}");

        public string? UploadedFileId { get; set; }

        public bool Completed { get; set; }
    }
}
