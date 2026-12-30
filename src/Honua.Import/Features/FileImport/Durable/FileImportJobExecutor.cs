// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Security;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;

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

        var request = parsed! with { ReportId = jobId, AppendOnceId = parsed.AppendOnceId ?? jobId };
        var runner = job.Spec.Parameters.TryGetValue(FileImportJobParameters.Runner, out var declaredRunner)
            && !string.IsNullOrWhiteSpace(declaredRunner)
                ? declaredRunner
                : ImportJobRunners.InProcess;
        var instanceId = ResolveInstanceId(runner);

        var existing = await progressStore.GetProgressAsync<ImportProgress>(jobId, cancellationToken).ConfigureAwait(false);
        var tenantId = ResolveTenantId(request, job, existing);
        request = tenantId is null ? request : request with { TenantId = tenantId };

        if (existing is { Status: ImportStatus.Completed })
        {
            // An earlier attempt finished the import and stopped before its job was marked complete.
            if (IsStagedUpload(request))
            {
                await using var cleanupScope = scopeFactory.CreateAsyncScope();
                await DeleteStagedCopyAsync(
                    jobId, cleanupScope.ServiceProvider.GetRequiredService<ICloudFileStorage>(), request.CloudFileId!).ConfigureAwait(false);
            }

            return Completed(existing.Warnings);
        }

        var processing = (existing ?? CreateInitialProgress(jobId, request, fileSize)) with
        {
            Status = ImportStatus.Processing,
            CompletedAt = null,
            ErrorMessage = null,
            ErrorCode = null,
            CurrentPhase = "Processing",
            TenantId = tenantId,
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
        var outcomeRecorded = false;
        using var jobTenant = BackgroundJobTenant.Begin(processing.TenantId);
        await using var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetService<RequestTenantContext>()?.Set(processing.TenantId, TenantContextSource.Header);
        try
        {
            try
            {
                try
                {
                    var active = request;
                    if (active.UsesObjectStore)
                    {
                        var source = new ImportSourceRead(scope.ServiceProvider, active);
                        var prepared = await source.RunAsync(() => MaterializeObjectStoreInputAsync(
                            new(scope.ServiceProvider, active, fileSize), cancellationToken)).ConfigureAwait(false);
                        active = prepared.Request;
                        materializedStream = prepared.MaterializedStream;
                        materializedTemp = prepared.MaterializedTemp;
                        stagedCloud = prepared.StagedCloud;
                        stagedCloudFileId = prepared.StagedCloudFileId;
                        stagedCopyIsReproducible = prepared.StagedCopyIsReproducible;
                        if (prepared.NeedsFullTextScan)
                        {
                            (active, materializedStream, materializedTemp, var contentError) = await ValidateMaterializedTextContentAsync(
                                active, materializedStream, materializedTemp, fileSize, cancellationToken).ConfigureAwait(false);
                            if (contentError is not null)
                            {
                                result = ImportResult.CreateFailure(request.TableName, SupportedFileFormat.GeoJson, contentError,
                                    errorCode: ImportValidationErrorCodes.SourceFileInvalid);
                                await source.ReportFailureAsync(BackgroundImportFailure.From(result)).ConfigureAwait(false);
                                goto AfterImport;
                            }
                        }
                    }
                    else if (IsStagedUpload(active))
                    {
                        stagedCloud = scope.ServiceProvider.GetService<ICloudFileStorage>();
                        stagedCloudFileId = active.CloudFileId;
                    }

                    var importService = scope.ServiceProvider.GetRequiredService<IFileImportService>();
                    result = await importService.ImportFileAsync(active, progress, cancellationToken).ConfigureAwait(false);

                AfterImport:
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
                    outcomeRecorded = true;
                    return NonRetryableFailure(new(null, LicenseExpiredMessage));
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
                outcomeRecorded = true;
                return NonRetryableFailure(failure);
            }

            await writer.CloseAndDrainAsync().ConfigureAwait(false);
            if (!result.Success)
            {
                Log.ImportFailed(logger, jobId, result.ErrorMessage ?? "unknown");
                var failure = BackgroundImportFailure.From(result);
                await WriteTerminalAsync(jobId, processing, ImportStatus.Failed, result, failure.Message).ConfigureAwait(false);
                outcomeRecorded = true;
                return NonRetryableFailure(failure, result.Warnings);
            }

            await RecordCommittedImportAsync(context).ConfigureAwait(false);
            await WriteTerminalAsync(jobId, processing, ImportStatus.Completed, result, result.ErrorMessage).ConfigureAwait(false);
            outcomeRecorded = true;
            await context.ReportProgressAsync(100, "Import completed", CancellationToken.None).ConfigureAwait(false);
            Log.ImportCompleted(logger, jobId, request.TableName, result.FeatureCount);
            return Completed(result.Warnings);
        }
        finally
        {
            // Until the outcome is recorded the job may be tried again, and only the upload's staged copy holds its bytes.
            if (stagedCloud is not null && !string.IsNullOrWhiteSpace(stagedCloudFileId)
                && (stagedCopyIsReproducible || outcomeRecorded))
            {
                await DeleteStagedCopyAsync(jobId, stagedCloud, stagedCloudFileId).ConfigureAwait(false);
            }
        }
    }

    private sealed record MaterializeObjectStoreArgs(IServiceProvider Services, ImportRequest Request, long FileSize);

    private sealed record MaterializedObjectStoreInput
    {
        public required ImportRequest Request { get; init; }

        public Stream? MaterializedStream { get; init; }

        public string? MaterializedTemp { get; init; }

        public ICloudFileStorage? StagedCloud { get; init; }

        public string? StagedCloudFileId { get; init; }

        public bool StagedCopyIsReproducible { get; init; }

        public bool NeedsFullTextScan { get; init; }
    }

    private static async Task<MaterializedObjectStoreInput> MaterializeObjectStoreInputAsync(
        MaterializeObjectStoreArgs args,
        CancellationToken cancellationToken)
    {
        var cloud = args.Services.GetService<ICloudFileStorage>();
        var validatingReader = new ValidatingObjectStoreReader(
            args.Services.GetRequiredService<IImportObjectStoreReader>(),
            args.Request.FileName,
            args.FileSize);
        var materialized = await ImportObjectStoreMaterializer.MaterializeAsync(
            new ImportObjectStoreMaterializer.Source
            {
                Request = args.Request,
                Reader = validatingReader,
                Connections = args.Services.GetRequiredService<IObjectStorageConnectionResolver>(),
                CloudStorage = cloud,
                ContentLength = args.FileSize > 0 ? args.FileSize : null,
            },
            cancellationToken).ConfigureAwait(false);
        var active = materialized.Request;
        var stream = materialized.DisposeStream ? active.FileStream : null;
        var temp = materialized.DeleteLocalFile ? active.LocalFilePath : null;
        var deleteCloud = materialized.DeleteCloudFile && cloud is not null;
        return new MaterializedObjectStoreInput
        {
            Request = active,
            MaterializedStream = stream,
            MaterializedTemp = temp,
            StagedCloud = deleteCloud ? cloud : null,
            StagedCloudFileId = deleteCloud ? active.CloudFileId : null,
            StagedCopyIsReproducible = deleteCloud,
            NeedsFullTextScan = validatingReader.NeedsFullTextScan,
        };
    }

    private static JobExecutionResult Completed(IReadOnlyList<string>? warnings)
        => JobExecutionResult.Succeeded(warnings) with { CompletedWithCommittedEffects = true };

    private async Task DeleteStagedCopyAsync(string jobId, ICloudFileStorage storage, string fileId)
    {
        try
        {
            // None so a cancelled import still deletes the staged copy.
            await storage.DeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception cleanupEx) when (cleanupEx is not OutOfMemoryException)
        {
            Log.ImportFaulted(logger, jobId, cleanupEx);
        }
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

    private static JobExecutionResult NonRetryableFailure(BackgroundImportFailure failure, IReadOnlyList<string>? warnings = null)
        => JobExecutionResult.Failed(failure.Message, warnings) with { ErrorCode = failure.Code, IsRetryable = false };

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

    private sealed class ValidatingObjectStoreReader(
        IImportObjectStoreReader inner,
        string fileName,
        long declaredFileSize) : IImportObjectStoreReader
    {
        private const int SignaturePrefixBytes = 8192;

        public bool NeedsFullTextScan { get; private set; }

        public Task<ImportObjectHead> HeadAsync(ImportObjectLocation location, CancellationToken cancellationToken)
            => inner.HeadAsync(location, cancellationToken);

        public async Task<Stream> OpenReadAsync(ImportObjectLocation location, string expectedETag, CancellationToken cancellationToken)
        {
            var stream = await inner.OpenReadAsync(location, expectedETag, cancellationToken).ConfigureAwait(false);
            try
            {
                // Buffer the first 8 KiB so FileUploadSecurity signature checks run before any
                // archive staging upload or format reader touches the bytes.
                var prefix = new byte[SignaturePrefixBytes];
                var readTotal = 0;
                while (readTotal < prefix.Length)
                {
                    var n = await stream.ReadAsync(prefix.AsMemory(readTotal, prefix.Length - readTotal), cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    readTotal += n;
                }

                var extension = Path.GetExtension(fileName).ToLowerInvariant();
                var isText = extension is ".json" or ".geojson" or ".csv" or ".kml" or ".gml" or ".wkt" or ".txt" or ".xml";
                if (isText)
                {
                    // Full text files need a complete stream scan for script patterns after materialization;
                    // still run the binary-signature check on the prefix up front to block disguised executables immediately.
                    NeedsFullTextScan = true;
                    var prefixCheck = await FileUploadSecurity.ValidateFileContentAsync(
                        fileName,
                        "application/octet-stream",
                        Math.Max(readTotal, declaredFileSize),
                        () => new MemoryStream(prefix, 0, readTotal, writable: false),
                        maxScanSizeBytes: readTotal,
                        cancellationToken).ConfigureAwait(false);
                    if (!prefixCheck.IsValid)
                    {
                        throw new InvalidDataException(prefixCheck.ErrorMessage ?? "File content validation failed.");
                    }
                }
                else
                {
                    var validation = await FileUploadSecurity.ValidateFileContentAsync(
                        fileName,
                        "application/octet-stream",
                        declaredFileSize > 0 ? declaredFileSize : readTotal,
                        () => new MemoryStream(prefix, 0, readTotal, writable: false),
                        maxScanSizeBytes: null,
                        cancellationToken).ConfigureAwait(false);
                    if (!validation.IsValid)
                    {
                        throw new InvalidDataException(validation.ErrorMessage ?? "File content validation failed.");
                    }
                }

                return new PrefixedReadStream(prefix, readTotal, stream);
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private sealed class PrefixedReadStream(byte[] prefix, int prefixLength, Stream tail) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => tail.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(count, prefixLength - _prefixOffset);
                Buffer.BlockCopy(prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }

            return tail.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - _prefixOffset);
                prefix.AsMemory(_prefixOffset, toCopy).CopyTo(buffer);
                _prefixOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return tail.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(count, prefixLength - _prefixOffset);
                Buffer.BlockCopy(prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return Task.FromResult(toCopy);
            }

            return tail.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tail.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await tail.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<(ImportRequest Active, Stream? MaterializedStream, string? MaterializedTemp, string? Error)> ValidateMaterializedTextContentAsync(
        ImportRequest active,
        Stream? materializedStream,
        string? materializedTemp,
        long declaredFileSize,
        CancellationToken cancellationToken)
    {
        const string octetStream = "application/octet-stream";

        if (!string.IsNullOrWhiteSpace(active.LocalFilePath) && File.Exists(active.LocalFilePath))
        {
            var size = declaredFileSize > 0 ? declaredFileSize : new FileInfo(active.LocalFilePath).Length;
            var validation = await FileUploadSecurity.ValidateFileContentAsync(
                active.FileName,
                octetStream,
                size,
                () => File.OpenRead(active.LocalFilePath),
                maxScanSizeBytes: null,
                cancellationToken).ConfigureAwait(false);
            return (active, materializedStream, materializedTemp, validation.IsValid ? null : (validation.ErrorMessage ?? "File content validation failed."));
        }

        if (active.FileStream is { } stream)
        {
            if (stream.CanSeek)
            {
                var origin = stream.Position;
                var size = declaredFileSize > 0 ? declaredFileSize : Math.Max(0, stream.Length - origin);
                var validation = await FileUploadSecurity.ValidateFileContentAsync(
                    active.FileName,
                    octetStream,
                    size,
                    () =>
                    {
                        stream.Position = origin;
                        return new NonClosingStream(stream);
                    },
                    maxScanSizeBytes: null,
                    cancellationToken).ConfigureAwait(false);
                stream.Position = origin;
                return (active, materializedStream, materializedTemp, validation.IsValid ? null : (validation.ErrorMessage ?? "File content validation failed."));
            }

            var spoolTemp = PrivateTempFile.NewPath("honua-import-spool-", ".tmp");
            try
            {
                await using (var dest = PrivateTempFile.Create(spoolTemp, FileOptions.Asynchronous | FileOptions.SequentialScan, bufferSize: 81920))
                {
                    await stream.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
                }

                if (materializedStream is not null)
                {
                    await materializedStream.DisposeAsync().ConfigureAwait(false);
                    materializedStream = null;
                }

                materializedTemp = spoolTemp;
                active = active with { FileStream = null, LocalFilePath = spoolTemp };
                var spooledSize = declaredFileSize > 0 ? declaredFileSize : new FileInfo(spoolTemp).Length;
                var spooledValidation = await FileUploadSecurity.ValidateFileContentAsync(
                    active.FileName,
                    octetStream,
                    spooledSize,
                    () => File.OpenRead(spoolTemp),
                    maxScanSizeBytes: null,
                    cancellationToken).ConfigureAwait(false);
                return (active, materializedStream, materializedTemp, spooledValidation.IsValid ? null : (spooledValidation.ErrorMessage ?? "File content validation failed."));
            }
            catch
            {
                try
                {
                    File.Delete(spoolTemp);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of interrupted spool file before rethrowing.
                }

                throw;
            }
        }

        return (active, materializedStream, materializedTemp, null);
    }

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) => base.Dispose(disposing);
    }

    private static string? ResolveTenantId(ImportRequest request, ExecutionJobRecord job, ImportProgress? existing)
        => !string.IsNullOrWhiteSpace(request.TenantId)
            ? request.TenantId
            : !string.IsNullOrWhiteSpace(job.Audit.TenantId)
                ? job.Audit.TenantId
                : existing?.TenantId;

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
            proposalId: request.ProposalId) with
        {
            TenantId = request.TenantId,
        };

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
