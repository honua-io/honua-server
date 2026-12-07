// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.ObjectStorage;

namespace Honua.Import.FileImport.Durable;

internal sealed partial class FileImportJobExecutor(
    IServiceScopeFactory scopeFactory,
    IUniversalProgressStore progressStore,
    ILogger<FileImportJobExecutor> logger,
    IInstanceIdentity? instanceIdentity = null,
    Honua.Core.Features.Licensing.Abstractions.ILicenseOperationPolicy? licensePolicy = null) : IJobExecutor
{
    internal const string AwsBatchJobIdVariable = "AWS_BATCH_JOB_ID";

    internal const string SafeImportFailureMessage = BackgroundImportFailure.GenericMessage;
    internal const string LicenseExpiredMessage = "license expired";
    private const string StagedUploadSourceKind = "cloud-file";
    private static readonly TimeSpan ProgressRetention = TimeSpan.FromDays(1);

    public ExecutionJobKind Kind => ExecutionJobKind.FileImport;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var jobId = job.OperationId;
        if (!FileImportJobParameters.TryParse(job.Spec.Parameters, out var parsed, out var fileSize, out var parseError))
        {
            Log.InvalidSpec(logger, jobId, parseError ?? "unknown");
            return JobExecutionResult.Failed($"Invalid file-import job spec: {parseError}");
        }

        var request = parsed! with { ReportId = jobId };
        var runner = job.Spec.Parameters.TryGetValue(FileImportJobParameters.Runner, out var declaredRunner)
            && !string.IsNullOrWhiteSpace(declaredRunner)
                ? declaredRunner
                : ImportJobRunners.InProcess;
        var instanceId = ResolveInstanceId(runner);

        var existing = await progressStore.GetProgressAsync<ImportProgress>(jobId, cancellationToken).ConfigureAwait(false);
        var processing = (existing ?? CreateInitialProgress(jobId, request, fileSize)) with
        {
            Status = ImportStatus.Processing,
            CompletedAt = null,
            ErrorMessage = null,
            ErrorCode = null,
            CurrentPhase = "Processing",
            Runner = runner,
            InstanceId = instanceId,
        };
        await progressStore.SetProgressAsync(jobId, processing, ProgressRetention, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(0, "Importing", cancellationToken).ConfigureAwait(false);
        Log.ImportStarted(logger, jobId, request.TableName, runner, instanceId ?? "unknown");

        var writer = new SerializedProgressWriter(progressStore, logger, jobId);
        var progress = new Progress<ImportProgress>(p => writer.Report(p with
        {
            JobId = jobId,
            // Only the returned result can publish a terminal receipt.
            Status = ImportStatus.Processing,
            CompletedAt = null,
            Schema = null,
            PhysicalTableName = null,
            ConnectionId = null,
            OperationInstanceId = request.OperationInstanceId,
            CorrelationId = request.CorrelationId,
            AuditId = request.AuditId,
            ProposalId = request.ProposalId,
            TenantId = processing.TenantId,
            SourceKind = processing.SourceKind,
            SourceUrl = processing.SourceUrl,
            CloudFileId = processing.CloudFileId,
            UploadId = processing.UploadId,
            Runner = runner,
            InstanceId = instanceId,
        }));

        // The worker loop already links license revocation into the job token; link it here too so
        // a revoked licence stops the import even under a custom token, and is reported as such.
        var licenseCancellation = licensePolicy?.OperationCancellation ?? CancellationToken.None;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, licenseCancellation);
        cancellationToken = linked.Token;

        ImportResult result;
        Stream? materializedStream = null;
        string? materializedTemp = null;
        ICloudFileStorage? stagedCloud = null;
        string? stagedCloudFileId = null;
        var stagedCopyIsReproducible = false;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            try
            {
                var active = request;
                if (active.UsesObjectStore)
                {
                    var cloud = scope.ServiceProvider.GetService<ICloudFileStorage>();
                    var materialized = await ImportObjectStoreMaterializer.MaterializeAsync(
                        new ImportObjectStoreMaterializer.Source
                        {
                            Request = active,
                            Reader = scope.ServiceProvider.GetRequiredService<IImportObjectStoreReader>(),
                            Connections = scope.ServiceProvider.GetRequiredService<IObjectStorageConnectionResolver>(),
                            CloudStorage = cloud,
                            ContentLength = fileSize > 0 ? fileSize : null,
                        },
                        cancellationToken).ConfigureAwait(false);
                    active = materialized.Request;
                    if (materialized.DisposeStream)
                    {
                        materializedStream = active.FileStream;
                    }

                    if (materialized.DeleteLocalFile)
                    {
                        materializedTemp = active.LocalFilePath;
                    }

                    if (materialized.DeleteCloudFile && cloud is not null)
                    {
                        stagedCloud = cloud;
                        stagedCloudFileId = active.CloudFileId;
                        stagedCopyIsReproducible = true;
                    }
                }
                else if (IsStagedUpload(active))
                {
                    stagedCloud = scope.ServiceProvider.GetService<ICloudFileStorage>();
                    stagedCloudFileId = active.CloudFileId;
                }

                var importService = scope.ServiceProvider.GetRequiredService<IFileImportService>();
                result = await importService.ImportFileAsync(active, progress, cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    // None, not the job token: a committed import still refreshes its snapshot when
                    // the worker token is already cancelled.
                    result = await ImportedSnapshotRefresher.RefreshAsync(
                        new(scope.ServiceProvider, ex => Log.SnapshotRefreshFailed(logger, jobId, ex)),
                        result,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                if (materializedStream is not null)
                {
                    await materializedStream.DisposeAsync().ConfigureAwait(false);
                }

                if (materializedTemp is not null)
                {
                    try
                    {
                        File.Delete(materializedTemp);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                    {
                        Log.ImportFaulted(logger, jobId, cleanupEx);
                    }
                }

                // A cancelled job may be handed back for retry, and only the upload's staged copy holds its bytes.
                if (stagedCloud is not null && !string.IsNullOrWhiteSpace(stagedCloudFileId)
                    && (stagedCopyIsReproducible || !cancellationToken.IsCancellationRequested))
                {
                    try
                    {
                        // None so a cancelled import still deletes the staged copy.
                        await stagedCloud.DeleteAsync(stagedCloudFileId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is not OutOfMemoryException)
                    {
                        Log.ImportFaulted(logger, jobId, cleanupEx);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Operator cancel, timeout or worker shutdown: JobExecutionService owns the durable
            // outcome (cancelled, failed or handed back for retry), and the job-status read
            // projects a terminal execution record onto this document.
            await writer.CloseAndDrainAsync().ConfigureAwait(false);
            if (licenseCancellation.IsCancellationRequested)
            {
                // Parity with the in-process runner: a partial import stopped by licence expiry is a
                // terminal failure, never a retry.
                await WriteTerminalAsync(jobId, processing, ImportStatus.Failed, null, LicenseExpiredMessage).ConfigureAwait(false);
                return NonRetryableFailure(LicenseExpiredMessage);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: any importer fault is a failed import. The detail is logged;
            // the job document carries the same safe message the in-process runner reports.
            Log.ImportFaulted(logger, jobId, ex);
            await writer.CloseAndDrainAsync().ConfigureAwait(false);
            var failure = BackgroundImportFailure.From(ex);
            var failed = ImportResult.CreateFailure(
                request.TableName, SupportedFileFormat.GeoJson, failure.Message, errorCode: failure.Code);
            await WriteTerminalAsync(jobId, processing, ImportStatus.Failed, failed, failure.Message).ConfigureAwait(false);
            return NonRetryableFailure(failure.Message);
        }

        await writer.CloseAndDrainAsync().ConfigureAwait(false);
        if (!result.Success)
        {
            Log.ImportFailed(logger, jobId, result.ErrorMessage ?? "unknown");
            var errorMessage = BackgroundImportFailure.From(result).Message;
            await WriteTerminalAsync(jobId, processing, ImportStatus.Failed, result, errorMessage).ConfigureAwait(false);
            return NonRetryableFailure(errorMessage, result.Warnings);
        }

        await RecordCommittedImportAsync(context).ConfigureAwait(false);
        await WriteTerminalAsync(jobId, processing, ImportStatus.Completed, result, result.ErrorMessage).ConfigureAwait(false);
        await context.ReportProgressAsync(100, "Import completed", CancellationToken.None).ConfigureAwait(false);
        Log.ImportCompleted(logger, jobId, request.TableName, result.FeatureCount);
        return JobExecutionResult.Succeeded(result.Warnings) with { CompletedWithCommittedEffects = true };
    }

    // The rows are committed: a cancel that lands from here on cannot undo them, so the job keeps its success.
    private async Task RecordCommittedImportAsync(IJobExecutionContext context)
    {
        try
        {
            await context.RecordCommittedEffectAsync($"honua:import:{context.OperationId}:committed", CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ImportFaulted(logger, context.OperationId, exception);
        }
    }

    private static bool IsStagedUpload(ImportRequest request)
        => string.Equals(request.SourceKind, StagedUploadSourceKind, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(request.CloudFileId);

    private static JobExecutionResult NonRetryableFailure(string message, IReadOnlyList<string>? warnings = null)
        => JobExecutionResult.Failed(message, warnings) with { IsRetryable = false };

    private string? ResolveInstanceId(string runner)
    {
        if (string.Equals(runner, ImportJobRunners.Batch, StringComparison.Ordinal)
            && Environment.GetEnvironmentVariable(AwsBatchJobIdVariable) is { Length: > 0 } batchJobId)
        {
            return batchJobId;
        }

        return instanceIdentity?.InstanceId;
    }

    private async Task WriteTerminalAsync(
        string jobId,
        ImportProgress fallback,
        ImportStatus status,
        ImportResult? result,
        string? errorMessage)
    {
        var current = await progressStore.GetProgressAsync<ImportProgress>(jobId, CancellationToken.None).ConfigureAwait(false)
            ?? fallback;
        var terminal = current with
        {
            Status = status,
            Schema = status == ImportStatus.Completed && result?.Success == true ? result.Schema : null,
            PhysicalTableName = status == ImportStatus.Completed && result?.Success == true ? result.PhysicalTableName : null,
            ConnectionId = null,
            FeaturesProcessed = result?.FeatureCount ?? current.FeaturesProcessed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = errorMessage,
            ErrorCode = result?.ErrorCode,
            Warnings = result?.Warnings ?? current.Warnings,
            DetectedSrid = result?.DetectedSrid ?? current.DetectedSrid,
            SourceSrid = result?.SourceSrid ?? current.SourceSrid,
            StoredSrid = result?.StoredSrid ?? current.StoredSrid,
            Reprojected = result?.Reprojected ?? current.Reprojected,
            CurrentPhase = status == ImportStatus.Completed ? "Import completed" : "Import failed",
            Runner = fallback.Runner,
            InstanceId = fallback.InstanceId,
        };
        await progressStore.SetProgressAsync(jobId, terminal, ProgressRetention, CancellationToken.None).ConfigureAwait(false);
    }

    private static ImportProgress CreateInitialProgress(string jobId, ImportRequest request, long fileSize)
        => ImportProgress.CreateInitial(
            jobId,
            request.TableName,
            default,
            fileSize > 0 ? fileSize : null,
            request.FileName,
            request.SourceKind,
            request.SourceUrl,
            request.CloudFileId,
            request.UploadId,
            operationInstanceId: request.OperationInstanceId,
            correlationId: request.CorrelationId,
            auditId: request.AuditId,
            proposalId: request.ProposalId);

    private sealed class SerializedProgressWriter(IUniversalProgressStore store, ILogger logger, string jobId)
    {
        private readonly Lock _gate = new();
        private Task _tail = Task.CompletedTask;
        private bool _closed;

        public void Report(ImportProgress progress)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                var previous = _tail;
                _tail = WriteAfterAsync(previous, progress);
            }
        }

        public Task CloseAndDrainAsync()
        {
            lock (_gate)
            {
                _closed = true;
                return _tail;
            }
        }

        private async Task WriteAfterAsync(Task previous, ImportProgress progress)
        {
            await previous.ConfigureAwait(false);
            try
            {
                await store.SetProgressAsync(jobId, progress, ProgressRetention, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Deliberately broad: a progress-store fault must not break the ordered chain or
                // fail the import; the terminal write records the outcome.
                Log.ProgressWriteFailed(logger, jobId, ex);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(7480, LogLevel.Warning, "File-import job {JobId} has an invalid spec: {Error}")]
        public static partial void InvalidSpec(ILogger logger, string jobId, string error);

        [LoggerMessage(7481, LogLevel.Information, "File-import job {JobId} started table={TableName} runner={Runner} instance={InstanceId}")]
        public static partial void ImportStarted(ILogger logger, string jobId, string tableName, string runner, string instanceId);

        [LoggerMessage(7482, LogLevel.Information, "File-import job {JobId} completed table={TableName} features={FeatureCount}")]
        public static partial void ImportCompleted(ILogger logger, string jobId, string tableName, int featureCount);

        [LoggerMessage(7483, LogLevel.Warning, "File-import job {JobId} failed: {Error}")]
        public static partial void ImportFailed(ILogger logger, string jobId, string error);

        [LoggerMessage(7484, LogLevel.Error, "File-import job {JobId} threw")]
        public static partial void ImportFaulted(ILogger logger, string jobId, Exception exception);

        [LoggerMessage(7485, LogLevel.Warning, "File-import job {JobId} could not refresh the published snapshot")]
        public static partial void SnapshotRefreshFailed(ILogger logger, string jobId, Exception exception);

        [LoggerMessage(7486, LogLevel.Warning, "File-import job {JobId} could not write progress")]
        public static partial void ProgressWriteFailed(ILogger logger, string jobId, Exception exception);
    }
}
