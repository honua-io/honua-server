// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Internal;

namespace Honua.FileStorage;

internal abstract partial class CloudFileStorageBase : ICloudFileStorage
{
    private const int DefaultMaxTrackedBatches = 1024;
    private static readonly TimeSpan DefaultBatchIndexRetention = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _batchTrackedAt = new(StringComparer.Ordinal);

    protected CloudFileStorageBase(ILogger logger, IUploadProgressStore progressStore)
    {
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ProgressStore = progressStore ?? throw new ArgumentNullException(nameof(progressStore));
    }

    internal int MaxTrackedBatches { get; init; } = DefaultMaxTrackedBatches;
    internal TimeSpan BatchIndexRetention { get; init; } = DefaultBatchIndexRetention;

    protected ILogger Logger { get; }

    protected IReadOnlyList<string> DeleteProtectedFolders { get; init; } = [];
    protected IUploadProgressStore ProgressStore { get; }
    protected ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> BatchIndex { get; } = new();
    protected ConcurrentDictionary<string, CancellationTokenSource> UploadCancellationTokens { get; } = new();

    protected static IReadOnlyList<string> NormalizeFolders(IEnumerable<string>? folders)
        => [.. (folders ?? []).Select(static folder => folder.Trim().Trim('/')).Where(static folder => folder.Length > 0)];

    protected bool RefusesDelete(string fileId)
    {
        if (MatchesProtectedFolder(fileId))
        {
            FileStorageLog.DeleteRefused(Logger, fileId);
            return true;
        }

        var prefix = ObjectKeyPrefix;
        if (!string.IsNullOrEmpty(prefix))
        {
            var trimmed = fileId.TrimStart('/');
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)
                && MatchesProtectedFolder(trimmed[prefix.Length..]))
            {
                FileStorageLog.DeleteRefused(Logger, fileId);
                return true;
            }
        }

        return false;
    }

    private bool MatchesProtectedFolder(string fileId)
    {
        var key = fileId.TrimStart('/');
        return DeleteProtectedFolders.Any(folder => key.StartsWith(folder + "/", StringComparison.Ordinal));
    }

    protected static void ValidateUploadRequest(FileUploadRequest request, bool conditional, string? expectedETag)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (conditional && expectedETag is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        }
    }

    protected async Task<(CancellationTokenSource Cancellation, long TotalBytes, UploadProgress Progress)> BeginUploadAsync(
        FileUploadRequest request, CancellationToken cancellationToken)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var totalBytes = request.SizeBytes ?? (request.Content.CanSeek ? request.Content.Length : 0);
        RegisterUploadCancellation(request.UploadId, cancellation);
        var progress = await InitializeUploadProgressAsync(request, totalBytes, cancellationToken);
        return (cancellation, totalBytes, progress);
    }

    protected async Task<UploadProgress> InitializeUploadProgressAsync(FileUploadRequest request, long totalBytes, CancellationToken cancellationToken)
    {
        var initial = UploadProgress.CreateInitial(request.UploadId, request.FileName, totalBytes, request.ContentType)
            with
        {
            TenantId = request.TenantId
        };
        await TrySetUploadProgressAsync(request.UploadId, initial, TimeSpan.FromHours(1), cancellationToken);
        ReportProgressToCaller(request.Progress, request.UploadId, initial);
        return initial;
    }

    public abstract CloudStorageProvider Provider { get; }

    public virtual string? ObjectKeyPrefix => null;

    public abstract Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default);

    public abstract Task<UploadResult> UploadIfMatchAsync(
        FileUploadRequest request,
        string? expectedETag,
        CancellationToken cancellationToken = default);

    public async Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var stream = new MemoryStream(request.Content);
        return await UploadAsync(new FileUploadRequest
        {
            Content = stream,
            FileName = request.FileName,
            ContentType = request.ContentType,
            ContentEncoding = request.ContentEncoding,
            CachePolicy = request.CachePolicy,
            SizeBytes = request.Content.Length,
            TimeToLive = request.TimeToLive,
            Metadata = request.Metadata,
            Folder = request.Folder
        }, cancellationToken);
    }

    public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        return ProgressStore.GetProgressAsync(uploadId, cancellationToken);
    }

    public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
        => ProgressStore.GetActiveUploadsAsync(cancellationToken);

    protected SerializedUploadProgressWriter CreateProgressWriter(string uploadId)
        => new(ProgressStore, Logger, uploadId);

    // A progress-store failure must not fail an upload that succeeded, except an out-of-memory condition.
    protected async Task TrySetUploadProgressAsync(
        string uploadId,
        UploadProgress progress,
        TimeSpan? ttl,
        CancellationToken cancellationToken)
    {
        try
        {
            await ProgressStore.SetProgressAsync(uploadId, progress, ttl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FileStorageLog.ProgressUpdateFailed(Logger, ex, uploadId);
        }
    }

    protected void ReportProgressToCaller(
        IProgress<UploadProgress>? progressReporter,
        string uploadId,
        UploadProgress progress)
    {
        if (progressReporter is null)
        {
            return;
        }

        try
        {
            // Intentional: a caller-supplied IProgress callback must never fault the
            // upload pipeline itself; log and continue.
            progressReporter.Report(progress);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FileStorageLog.ProgressUpdateFailed(Logger, ex, uploadId);
        }
    }

    public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default)
        => CancelUploadInternalAsync(uploadId, cancellationToken);

    public abstract Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default);

    public virtual Task<Stream?> DownloadIfMatchAsync(string fileId, string expectedETag, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Conditional artifact reads are not supported by this storage provider.");


    public async Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default)
    {
        await using var stream = await DownloadAsync(fileId, cancellationToken);
        if (stream is null)
        {
            return null;
        }

        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        return memoryStream.ToArray();
    }

    public abstract Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default);

    public abstract Task<bool> DeleteIfMatchAsync(
        string fileId,
        string expectedETag,
        CancellationToken cancellationToken = default);

    public virtual async Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stopwatch = Stopwatch.StartNew();
        var batchId = Guid.NewGuid().ToString("N");
        var state = new BatchUploadState(batchId, RegisterBatchIndexEntry(batchId));
        var completedNormally = false;
        try
        {
            var failureResult = await UploadBatchFilesAsync(request, state, cancellationToken);
            if (failureResult is not null)
            {
                stopwatch.Stop();
                return BatchUploadResult.CreateFailure(batchId, state.FailedFiles, stopwatch.Elapsed);
            }

            completedNormally = true;
        }
        finally
        {
            if (!completedNormally || state.UploadedFiles.Count == 0)
            {
                RemoveBatchIndexEntry(batchId);
            }
        }

        stopwatch.Stop();
        return state.FailedFiles.Count > 0
            ? BatchUploadResult.CreatePartialSuccess(batchId, state.UploadedFiles, state.FailedFiles, stopwatch.Elapsed)
            : BatchUploadResult.CreateSuccess(batchId, state.UploadedFiles, stopwatch.Elapsed);
    }

    private ConcurrentDictionary<string, byte> RegisterBatchIndexEntry(string batchId)
    {
        PruneBatchIndex();
        var batchFiles = new ConcurrentDictionary<string, byte>();
        BatchIndex[batchId] = batchFiles;
        _batchTrackedAt[batchId] = DateTimeOffset.UtcNow;
        return batchFiles;
    }

    private async Task<BatchUploadResult?> UploadBatchFilesAsync(
        BatchUploadRequest request,
        BatchUploadState state,
        CancellationToken cancellationToken)
    {
        foreach (var file in request.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await UploadAsync(CreateBatchFileUploadRequest(request, file, state.BatchId), cancellationToken);
            if (result.Success && result.File is not null)
            {
                state.UploadedFiles.Add(result.File);
                _ = state.BatchFiles.TryAdd(result.File.FileId, 0);
                continue;
            }

            state.FailedFiles[file.FileName] = "File upload failed.";
            if (!request.ContinueOnError)
            {
                await RollbackBatchUploadsAsync(state.BatchId, state.UploadedFiles, cancellationToken);
                return BatchUploadResult.CreateFailure(state.BatchId, state.FailedFiles, TimeSpan.Zero);
            }
        }

        return null;
    }

    private static FileUploadRequest CreateBatchFileUploadRequest(
        BatchUploadRequest request,
        BatchFileItem file,
        string batchId)
        => new()
        {
            Content = file.Content,
            FileName = file.FileName,
            ContentType = file.ContentType,
            CachePolicy = request.CachePolicy,
            SizeBytes = file.SizeBytes,
            TimeToLive = request.TimeToLive,
            Metadata = file.Metadata.Add("BatchId", batchId),
            Folder = request.Folder ?? batchId
        };

    private async Task RollbackBatchUploadsAsync(
        string batchId,
        List<CloudFile> uploadedFiles,
        CancellationToken cancellationToken)
    {
        foreach (var uploaded in uploadedFiles)
        {
            await DeleteBatchFileAsync(uploaded.FileId, cancellationToken);
        }

        RemoveBatchIndexEntry(batchId);
    }

    private sealed class BatchUploadState(string batchId, ConcurrentDictionary<string, byte> batchFiles)
    {
        public string BatchId { get; } = batchId;
        public ConcurrentDictionary<string, byte> BatchFiles { get; } = batchFiles;
        public List<CloudFile> UploadedFiles { get; } = [];
        public Dictionary<string, string> FailedFiles { get; } = [];
    }

    public virtual async Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        _batchTrackedAt.TryRemove(batchId, out _);
        if (BatchIndex.TryRemove(batchId, out var fileIds))
        {
            var deletedCount = 0;
            // Not converted to `.Where(...)`: the predicate is an awaited async delete call
            // that must run sequentially per file (not fanned out via Task.WhenAll), so a
            // synchronous LINQ filter cannot express it.
            foreach (var fileId in fileIds.Keys)
            {
                deletedCount += await DeleteBatchFileAsync(fileId, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }

            if (deletedCount > 0)
            {
                FileStorageLog.BatchDeleted(Logger, batchId, deletedCount);
            }

            return deletedCount;
        }

        return await DeleteByPrefixAsync(batchId, cancellationToken);
    }

    private void RemoveBatchIndexEntry(string batchId)
    {
        BatchIndex.TryRemove(batchId, out _);
        _batchTrackedAt.TryRemove(batchId, out _);
    }

    private void PruneBatchIndex()
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - BatchIndexRetention;
        foreach (var entry in _batchTrackedAt)
        {
            if (entry.Value <= cutoff)
            {
                RemoveBatchIndexEntry(entry.Key);
            }
        }

        if (BatchIndex.Count < MaxTrackedBatches)
        {
            return;
        }

        var excess = BatchIndex.Count - MaxTrackedBatches + 1;
        foreach (var oldest in _batchTrackedAt.OrderBy(static pair => pair.Value).Take(excess))
        {
            RemoveBatchIndexEntry(oldest.Key);
        }

        // Also bound entries added directly by subclasses without going through UploadBatchAsync.
        if (BatchIndex.Count >= MaxTrackedBatches)
        {
            var remainingExcess = BatchIndex.Count - MaxTrackedBatches + 1;
            foreach (var key in BatchIndex.Keys.Take(remainingExcess))
            {
                RemoveBatchIndexEntry(key);
            }
        }
    }

    public abstract Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default);

    public abstract Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default);

    public abstract Task<IReadOnlyList<CloudFile>> ListFilesAsync(
        string? folder = null,
        int maxResults = 1000,
        bool includeMetadata = true,
        CancellationToken cancellationToken = default);

    public abstract Task<string?> GetPresignedUrlAsync(
        string fileId,
        TimeSpan? expiresIn = null,
        CancellationToken cancellationToken = default);

    public abstract Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(
        string fileName,
        string contentType,
        TimeSpan? expiresIn = null,
        string? folder = null,
        CancellationToken cancellationToken = default);

    public abstract Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default);

    protected virtual Task<bool> DeleteBatchFileAsync(string fileId, CancellationToken cancellationToken)
        => DeleteAsync(fileId, cancellationToken);

    protected virtual Task<int> DeleteByPrefixAsync(string batchId, CancellationToken cancellationToken)
        => Task.FromResult(0);

    protected static (string ProgressMessage, string ResultMessage) ResolveArgumentFailureMessages(ArgumentException exception)
    {
        // Only expose folder-validation details because folder originates from request input.
        if (string.Equals(exception.ParamName, "folder", StringComparison.Ordinal))
        {
            return (exception.Message, exception.Message);
        }

        return ("File upload failed", "File upload failed.");
    }

    protected static void ValidatePresignedUploadArguments(
        string fileName,
        string contentType,
        CancellationToken cancellationToken,
        bool checkCancellation = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        if (checkCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    protected async Task<UploadResult> ReportFailedUploadAsync(
        string uploadId,
        FileUploadRequest request,
        Stopwatch stopwatch,
        long totalBytes,
        DateTimeOffset startedAt,
        Exception ex,
        string progressMessage,
        string resultMessage)
    {
        stopwatch.Stop();

        var failedProgress = new UploadProgress
        {
            TenantId = request.TenantId,
            UploadId = uploadId,
            Status = OperationStatus.Failed,
            BytesUploaded = 0,
            TotalBytes = totalBytes,
            FileName = request.FileName,
            ContentType = request.ContentType,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = progressMessage,
            CurrentPhase = "Failed"
        };
        await TrySetUploadProgressAsync(uploadId, failedProgress, TimeSpan.FromMinutes(10), CancellationToken.None);
        ReportProgressToCaller(request.Progress, uploadId, failedProgress);
        FileStorageLog.FileUploadFailed(Logger, ex, request.FileName);
        return UploadResult.CreateFailure(resultMessage, stopwatch.Elapsed) with { IsAccessDenied = IsAccessDenied(ex) };
    }

    protected virtual bool IsAccessDenied(Exception exception) => false;

    protected async Task ReportCancelledUploadAsync(
        string uploadId,
        FileUploadRequest request,
        long totalBytes,
        DateTimeOffset startedAt)
    {
        var cancelledProgress = new UploadProgress
        {
            TenantId = request.TenantId,
            UploadId = uploadId,
            Status = OperationStatus.Cancelled,
            BytesUploaded = 0,
            TotalBytes = totalBytes,
            FileName = request.FileName,
            ContentType = request.ContentType,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Upload was cancelled",
            CurrentPhase = "Cancelled"
        };
        await TrySetUploadProgressAsync(uploadId, cancelledProgress, TimeSpan.FromMinutes(10), CancellationToken.None);
        ReportProgressToCaller(request.Progress, uploadId, cancelledProgress);
    }

    protected sealed class SerializedUploadProgressWriter
    {
        private readonly IUploadProgressStore _progressStore;
        private readonly ILogger _logger;
        private readonly string _uploadId;
        private readonly object _gate = new();
        private Task _tail = Task.CompletedTask;
        private bool _closed;

        public SerializedUploadProgressWriter(
            IUploadProgressStore progressStore,
            ILogger logger,
            string uploadId)
        {
            _progressStore = progressStore;
            _logger = logger;
            _uploadId = uploadId;
        }

        public void Report(UploadProgress progress)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                var previous = _tail;
                _tail = StoreAfterPreviousAsync(previous, progress);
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

        private async Task StoreAfterPreviousAsync(Task previous, UploadProgress progress)
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
            {
                // Intentional: StoreAsync logs and swallows persistence failures; this keeps
                // the serialized chain intact if a future change lets one escape.
            }

            await StoreAsync(progress).ConfigureAwait(false);
        }

        private async Task StoreAsync(UploadProgress progress)
        {
            try
            {
                await _progressStore
                    .TrySetUnlessEndedAsync(progress, TimeSpan.FromHours(1), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FileStorageLog.ProgressUpdateFailed(_logger, ex, _uploadId);
            }
        }
    }

    protected async Task<bool> CancelUploadInternalAsync(string uploadId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);

        if (UploadCancellationTokens.TryGetValue(uploadId, out var cancellationSource))
        {
            var signalled = await TryCancelSourceAsync(cancellationSource).ConfigureAwait(false);
            if (!signalled)
            {
                return await CancelElsewhereAsync(uploadId, cancellationToken).ConfigureAwait(false);
            }

            var currentProgress = await ProgressStore.GetProgressAsync(uploadId, cancellationToken);
            if (currentProgress != null && currentProgress.Status == OperationStatus.Processing)
            {
                var cancelledProgress = currentProgress with
                {
                    Status = OperationStatus.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Cancelled"
                };
                await TrySetUploadProgressAsync(uploadId, cancelledProgress, TimeSpan.FromMinutes(10), cancellationToken);
            }

            // Enhanced cleanup: Attempt to cleanup any partially uploaded files
            await CleanupCancelledUploadResourcesAsync(uploadId, cancellationToken).ConfigureAwait(false);

            return true;
        }

        return await CancelElsewhereAsync(uploadId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TryCancelSourceAsync(CancellationTokenSource cancellationSource)
    {
        try
        {
            if (cancellationSource.IsCancellationRequested)
            {
                return false;
            }

            await cancellationSource.CancelAsync().ConfigureAwait(false);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    protected virtual async Task CleanupCancelledUploadResourcesAsync(string uploadId, CancellationToken cancellationToken)
    {
        try
        {
            // Try to find and delete any partially uploaded files associated with this upload
            // This prevents storage bloat from cancelled uploads
            var progress = await ProgressStore.GetProgressAsync(uploadId, cancellationToken).ConfigureAwait(false);
            if (progress?.CloudFileId != null && !string.IsNullOrEmpty(progress.CloudFileId))
            {
                // Delete the partially uploaded cloud file
                var deleted = await DeleteAsync(progress.CloudFileId, cancellationToken).ConfigureAwait(false);
                if (deleted)
                {
                    FileStorageLog.CleanupCancelledUpload(Logger, uploadId, progress.CloudFileId);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Log but don't throw - cleanup is best-effort
            FileStorageLog.CleanupCancelledUploadFailed(Logger, uploadId, ex);
        }
    }
}
