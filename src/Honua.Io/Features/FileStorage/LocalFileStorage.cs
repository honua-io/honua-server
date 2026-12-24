// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Internal;
using Microsoft.Extensions.Options;

namespace Honua.FileStorage;

internal sealed class LocalFileStorage : CloudFileStorageBase
{
    private const int MutationLockStripeCount = 64;
    private readonly LocalStorageOptions _options;
    private readonly ConcurrentDictionary<string, CloudFile> _fileIndex;
    private readonly ConcurrentDictionary<string, string> _metadataFilePaths = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _mutationLocks = Enumerable.Range(0, MutationLockStripeCount)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();
    private readonly string _basePath;
    private readonly string _metadataPath;

    public LocalFileStorage(
        IOptions<LocalStorageOptions> options,
        ILogger<LocalFileStorage> logger,
        IUploadProgressStore progressStore)
        : base(logger, progressStore)
    {
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _basePath = _options.ResolveBasePath();
        // ".metadata" is a compile-time relative literal, so it cannot be rooted and this
        // combine can never silently drop _basePath.
        _metadataPath = Path.Join(_basePath, ".metadata");
        _fileIndex = new ConcurrentDictionary<string, CloudFile>();

        InitializeStorage();
    }

    public override CloudStorageProvider Provider => CloudStorageProvider.Local;

    public override Task<UploadResult> UploadAsync(
        FileUploadRequest request,
        CancellationToken cancellationToken = default)
        => UploadCoreAsync(request, conditional: false, expectedETag: null, cancellationToken);

    public override Task<UploadResult> UploadIfMatchAsync(
        FileUploadRequest request,
        string? expectedETag,
        CancellationToken cancellationToken = default)
        => UploadCoreAsync(request, conditional: true, expectedETag, cancellationToken);

    private async Task<UploadResult> UploadCoreAsync(
        FileUploadRequest request,
        bool conditional,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (conditional && expectedETag is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        }

        var stopwatch = Stopwatch.StartNew();
        var uploadId = request.UploadId;
        // Not a `using` declaration: this token source is published to UploadCancellationTokens
        // below and must outlive this method call so a concurrent CancelUploadAsync request (on
        // another request/thread) can look it up and cancel it. Ownership transfers to whichever
        // path removes it from the dictionary first; the finally block below disposes it once
        // this upload's own processing has removed its entry.
        var linkedCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SerializedUploadProgressWriter? progressWriter = null;
        SemaphoreSlim? mutationLock = null;
        var mutationLockHeld = false;
        string? pendingPath = null;
        string? unpublishedPath = null;
        var published = false;

        // Store cancellation token for potential cancellation
        UploadCancellationTokens[uploadId] = linkedCancellationSource;
        _ = CancelWhenRequestedElsewhereAsync(uploadId, linkedCancellationSource);

        try
        {
            var totalBytes = request.SizeBytes ?? (request.Content.CanSeek ? request.Content.Length : 0);
            var initialProgress = UploadProgress.CreateInitial(uploadId, request.FileName, totalBytes, request.ContentType) with { TenantId = request.TenantId };

            // Store initial progress
            await TrySetUploadProgressAsync(uploadId, initialProgress, TimeSpan.FromHours(1), cancellationToken);

            // Report initial progress if callback provided
            ReportProgressToCaller(request.Progress, uploadId, initialProgress);

            string fileId;
            string storagePath;
            if (!string.IsNullOrWhiteSpace(request.ObjectKeyOverride))
            {
                ValidateObjectKeyOverride(request.ObjectKeyOverride);
                fileId = request.ObjectKeyOverride;
                storagePath = request.ObjectKeyOverride;
            }
            else
            {
                fileId = GenerateFileId();
                storagePath = BuildStoragePath(fileId, request.FileName, request.Folder);
            }

            // Logical keys remain stable; physical generations are never overwritten in place.
            var extension = Path.GetExtension(storagePath);
            var generationId = Guid.NewGuid().ToString("N");
            storagePath = storagePath[..^extension.Length] + ".honua-" + generationId + extension;
            var fullPath = GetSafeFullPath(storagePath);
            pendingPath = fullPath + ".pending";
            unpublishedPath = fullPath;

            mutationLock = GetMutationLock(fileId);
            await mutationLock.WaitAsync(linkedCancellationSource.Token).ConfigureAwait(false);
            mutationLockHeld = true;

            if (conditional)
            {
                _fileIndex.TryGetValue(fileId, out var current);
                var preconditionMatches = expectedETag is null
                    ? current is null
                    : current is not null
                      && string.Equals(current.ETag, expectedETag, StringComparison.Ordinal);
                if (!preconditionMatches)
                {
                    throw new InvalidOperationException(
                        $"The object '{fileId}' changed before the conditional upload could commit.");
                }
            }

            _fileIndex.TryGetValue(fileId, out var previousGeneration);

            // Ensure directory exists
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Write file content with progress tracking
            string? contentHash;
            long sizeBytes;

            await using (var fileStream = new FileStream(pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                using var hashAlgorithm = SHA256.Create();
                await using var cryptoStream = new CryptoStream(fileStream, hashAlgorithm, CryptoStreamMode.Write, leaveOpen: true);

                // Wrap the source stream with progress tracking if progress callback provided
                Stream sourceStream = request.Content;
                if (request.Progress != null)
                {
                    var writer = CreateProgressWriter(uploadId);
                    progressWriter = writer;
                    var progressTracker = new Progress<UploadProgress>(progress =>
                    {
                        progress = progress with { TenantId = request.TenantId, StartedAt = initialProgress.StartedAt };
                        writer.Report(progress);
                        ReportProgressToCaller(request.Progress, uploadId, progress);
                    });
                    sourceStream = new ProgressTrackingStream(request.Content, progressTracker, uploadId, request.FileName, totalBytes);
                }

                await sourceStream.CopyToAsync(cryptoStream, linkedCancellationSource.Token);
                await cryptoStream.FlushFinalBlockAsync(linkedCancellationSource.Token);

                if (sourceStream != request.Content)
                {
                    await sourceStream.DisposeAsync();
                }

                contentHash = Convert.ToHexString(hashAlgorithm.Hash ?? []);
                sizeBytes = fileStream.Length;
            }

            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            var uploadedAt = DateTimeOffset.UtcNow;
            var expiresAt = request.TimeToLive.HasValue
                ? uploadedAt.Add(request.TimeToLive.Value)
                : (DateTimeOffset?)null;

            var cloudFile = new CloudFile
            {
                FileId = fileId,
                FileName = request.FileName,
                StoragePath = storagePath,
                ContentType = request.ContentType,
                SizeBytes = sizeBytes,
                UploadedAt = uploadedAt,
                ExpiresAt = expiresAt,
                ContentHash = contentHash,
                ETag = generationId,
                CacheControl = StoredObjectCacheControl.For(request.CachePolicy),
                Metadata = request.Metadata.Add("UploadId", uploadId),
                Provider = CloudStorageProvider.Local
            };

            // Publish a complete generation through one atomic metadata-pointer replacement.
            // A process interruption before this move retains the previous pointer; after it, restart sees
            // the new complete bytes. Unreferenced staging remnants are never served.
            File.Move(pendingPath, fullPath);
            pendingPath = null;
            await SaveMetadataAsync(cloudFile, linkedCancellationSource.Token).ConfigureAwait(false);
            _fileIndex[fileId] = cloudFile;
            published = true;
            if (previousGeneration is not null && previousGeneration.StoragePath != storagePath)
            {
                TryDeleteGeneration(GetSafeFullPath(previousGeneration.StoragePath), fileId);
            }

            // Report completion
            var completedProgress = new UploadProgress
            {
                TenantId = request.TenantId,
                UploadId = uploadId,
                Status = OperationStatus.Completed,
                BytesUploaded = sizeBytes,
                TotalBytes = totalBytes,
                FileName = request.FileName,
                ContentType = request.ContentType,
                CloudFileId = fileId,
                StartedAt = initialProgress.StartedAt,
                CompletedAt = uploadedAt,
                CurrentPhase = "Upload completed"
            };
            await TrySetUploadProgressAsync(uploadId, completedProgress, TimeSpan.FromHours(1), cancellationToken);
            ReportProgressToCaller(request.Progress, uploadId, completedProgress);

            stopwatch.Stop();
            FileStorageLog.FileUploaded(
                Logger,
                request.FileName,
                sizeBytes,
                fileId,
                stopwatch.ElapsedMilliseconds);

            return UploadResult.CreateSuccess(cloudFile, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (linkedCancellationSource.Token.IsCancellationRequested)
        {
            stopwatch.Stop();
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            var startedAt = DateTimeOffset.UtcNow - stopwatch.Elapsed;
            await ReportCancelledUploadAsync(uploadId, request, request.SizeBytes ?? 0, startedAt);
            throw;
        }
        catch (ArgumentException ex) when (string.Equals(ex.ParamName, "folder", StringComparison.Ordinal))
        {
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            var startedAt = DateTimeOffset.UtcNow - stopwatch.Elapsed;
            var (progressMessage, resultMessage) = ResolveArgumentFailureMessages(ex);
            return await ReportFailedUploadAsync(
                uploadId,
                request,
                stopwatch,
                request.SizeBytes ?? 0,
                startedAt,
                ex,
                progressMessage,
                resultMessage);
        }
        // Intentionally generic: this is the top-level boundary for the upload operation
        // (after the specific cancellation/argument catches above) and must convert any
        // remaining failure — filesystem, hashing, or downstream progress-store errors —
        // into a reported failed-upload result instead of throwing out of the API.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            var startedAt = DateTimeOffset.UtcNow - stopwatch.Elapsed;
            return await ReportFailedUploadAsync(
                uploadId,
                request,
                stopwatch,
                request.SizeBytes ?? 0,
                startedAt,
                ex,
                "File upload failed",
                "File upload failed.");
        }
        finally
        {
            if (pendingPath is not null)
            {
                TryDeleteGeneration(pendingPath, uploadId);
            }
            if (!published && unpublishedPath is not null)
            {
                TryDeleteGeneration(unpublishedPath, uploadId);
            }
            if (mutationLockHeld)
            {
                mutationLock!.Release();
            }

            // Clean up cancellation token
            UploadCancellationTokens.TryRemove(uploadId, out _);
            DeferredDisposal.Dispose(linkedCancellationSource);
        }
    }

    public override Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
        => OpenGenerationAsync(fileId, expectedETag: null, cancellationToken);

    public override Task<Stream?> DownloadIfMatchAsync(string fileId, string expectedETag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        return OpenGenerationAsync(fileId, expectedETag, cancellationToken);
    }

    private async Task<Stream?> OpenGenerationAsync(string fileId, string? expectedETag, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        var mutationLock = GetMutationLock(fileId);
        await mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_fileIndex.TryGetValue(fileId, out var cloudFile))
            {
                return null;
            }
            if (expectedETag is not null && !string.Equals(expectedETag, cloudFile.ETag, StringComparison.Ordinal))
            {
                throw new CloudFileRevisionChangedException();
            }
            var fullPath = GetSafeFullPath(cloudFile.StoragePath);
            if (!File.Exists(fullPath))
            {
                FileStorageLog.FileMissingOnDisk(Logger, fileId);
                return null;
            }
            // Managed writes publish a new immutable path. Once opened, the OS handle
            // pins these bytes while allowing other readers and replacement cleanup.
            return new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 81920, true);
        }
        finally
        {
            mutationLock.Release();
        }
    }

    private void TryDeleteGeneration(string path, string fileId)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileStorageLog.FileDeleteFailed(Logger, ex, fileId);
        }
    }

    public override async Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        var mutationLock = GetMutationLock(fileId);
        await mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_fileIndex.TryRemove(fileId, out var cloudFile))
            {
                return false;
            }

            return await DeleteRemovedFileAsync(fileId, cloudFile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutationLock.Release();
        }
    }

    private async Task<bool> DeleteRemovedFileAsync(
        string fileId,
        CloudFile cloudFile,
        CancellationToken cancellationToken)
    {

        var fullPath = GetSafeFullPath(cloudFile.StoragePath);
        var metadataFile = GetMetadataFilePath(fileId);

        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            if (File.Exists(metadataFile))
            {
                File.Delete(metadataFile);
            }

            if (_metadataFilePaths.TryRemove(fileId, out var loadedMetadataFile)
                && !string.Equals(loadedMetadataFile, metadataFile, StringComparison.Ordinal)
                && File.Exists(loadedMetadataFile))
            {
                File.Delete(loadedMetadataFile);
            }

            // Remove from batch index if present
            foreach (var batch in BatchIndex)
            {
                _ = batch.Value.TryRemove(fileId, out _);
            }
        }
        // Intentionally generic: any filesystem failure while deleting the blob or its metadata
        // must roll back the in-memory index consistently before propagating.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FileStorageLog.FileDeleteFailed(Logger, ex, fileId);
            // Re-add to index since deletion failed
            _ = _fileIndex.TryAdd(fileId, cloudFile);
            throw;
        }

        await CleanupUploadProgressAsync(fileId, cloudFile, cancellationToken).ConfigureAwait(false);
        FileStorageLog.FileDeleted(Logger, fileId);
        return true;
    }

    private async Task CleanupUploadProgressAsync(
        string fileId,
        CloudFile cloudFile,
        CancellationToken cancellationToken)
    {
        if (!cloudFile.Metadata.TryGetValue("UploadId", out var uploadId))
        {
            return;
        }

        try
        {
            await ProgressStore.DeleteProgressAsync(uploadId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            FileStorageLog.FileDeleteFailed(Logger, ex, fileId);
        }
    }

    protected override async Task<bool> DeleteBatchFileAsync(string fileId, CancellationToken cancellationToken)
    {
        try
        {
            return await DeleteAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            FileStorageLog.FileDeleteFailed(Logger, ex, fileId);
            return false;
        }
    }

    public override async Task<bool> DeleteIfMatchAsync(
        string fileId,
        string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);

        var mutationLock = GetMutationLock(fileId);
        await mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_fileIndex.TryGetValue(fileId, out var current)
                || !string.Equals(current.ETag, expectedETag, StringComparison.Ordinal)
                || !((ICollection<KeyValuePair<string, CloudFile>>)_fileIndex)
                    .Remove(new KeyValuePair<string, CloudFile>(fileId, current)))
            {
                return false;
            }

            return await DeleteRemovedFileAsync(fileId, current, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutationLock.Release();
        }
    }

    public override Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        _fileIndex.TryGetValue(fileId, out var cloudFile);
        return Task.FromResult(cloudFile);
    }

    public override Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        var exists = _fileIndex.ContainsKey(fileId);
        return Task.FromResult(exists);
    }

    public override Task<IReadOnlyList<CloudFile>> ListFilesAsync(
        string? folder = null,
        int maxResults = 1000,
        bool includeMetadata = true,
        CancellationToken cancellationToken = default)
    {
        // The local index already holds the full CloudFile (including metadata and expiry), so
        // includeMetadata cannot save any work here and is intentionally ignored.
        _ = includeMetadata;
        var prefix = NormalizeListPrefix(folder);
        var files = _fileIndex.Values
            .Where(f => prefix is null || MatchesFolderPrefix(f.StoragePath, prefix))
            .OrderByDescending(f => f.UploadedAt)
            .Take(maxResults)
            .ToList();

        return Task.FromResult<IReadOnlyList<CloudFile>>(files);
    }

    private static string? NormalizeListPrefix(string? folder)
    {
        var prefix = CloudStoragePath.BuildPrefix(folder, prefix: null);
        if (prefix is null)
        {
            return null;
        }

        ValidateReservedFolder(prefix);
        return prefix;
    }

    private static bool MatchesFolderPrefix(string storagePath, string prefix)
        => storagePath.Replace('\\', '/').TrimStart('/')
            .StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    public override Task<string?> GetPresignedUrlAsync(
        string fileId,
        TimeSpan? expiresIn = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        // For local storage, we return the file path as a "URL"
        // In production, cloud providers would return actual presigned URLs
        if (!_fileIndex.TryGetValue(fileId, out var cloudFile))
        {
            return Task.FromResult<string?>(null);
        }

        var fullPath = GetSafeFullPath(cloudFile.StoragePath);
        return Task.FromResult<string?>(ToAbsoluteFileUri(fullPath));
    }

    public override Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(
        string fileName,
        string contentType,
        TimeSpan? expiresIn = null,
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePresignedUploadArguments(fileName, contentType, cancellationToken, checkCancellation: false);

        // For local storage, we generate a file ID and path
        // Real cloud implementations would provide presigned upload URLs
        var fileId = GenerateFileId();
        var storagePath = BuildStoragePath(fileId, fileName, folder);
        var fullPath = GetSafeFullPath(storagePath);

        // Ensure directory exists
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return Task.FromResult<(string Url, string FileId)?>(
            (ToAbsoluteFileUri(fullPath), fileId));
    }

    public override async Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var expiredFiles = _fileIndex.Values
            .Where(f => f.ExpiresAt.HasValue && f.ExpiresAt.Value <= now)
            .ToList();

        // Not a `.Where(...).Count()`: DeleteIfMatchAsync is an awaited side-effecting deletion
        // attempted for every expired file, not a pure predicate, so every element must still
        // be visited regardless of its outcome; only the counting is conditional.
        var cleanedCount = 0;
        // codeql[cs/linq/missed-where]: awaits a delete for every expired file, so the count is not a pure filter
        foreach (var file in expiredFiles)
        {
            if (string.IsNullOrWhiteSpace(file.ETag))
            {
                continue;
            }

            try
            {
                cleanedCount += await DeleteIfMatchAsync(file.FileId, file.ETag, cancellationToken)
                    .ConfigureAwait(false) ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                FileStorageLog.FileDeleteFailed(Logger, ex, file.FileId);
            }
        }

        if (cleanedCount > 0)
        {
            FileStorageLog.ExpiredFilesCleaned(Logger, cleanedCount);
        }

        return cleanedCount;
    }

    private void InitializeStorage()
    {
        if (_options.CreateDirectoryIfNotExists && !Directory.Exists(_basePath))
        {
            Directory.CreateDirectory(_basePath);
            FileStorageLog.StorageDirectoryCreated(Logger, _basePath);
        }

        if (!Directory.Exists(_metadataPath))
        {
            Directory.CreateDirectory(_metadataPath);
        }

        // Load existing metadata
        LoadExistingMetadata();
    }

    private void LoadExistingMetadata()
    {
        if (!Directory.Exists(_metadataPath))
        {
            return;
        }

        var metadataFiles = Directory.GetFiles(_metadataPath, "*.json");
        foreach (var file in metadataFiles)
        {
            try
            {
                var json = File.ReadAllText(file);
                var cloudFile = JsonSerializer.Deserialize(json, FileStorageJsonContext.Default.CloudFile);
                if (cloudFile is not null)
                {
                    // Metadata written before generation validators were introduced has no
                    // ETag. Give that on-disk generation a stable legacy validator at startup
                    // so expiry cleanup can remain conditional instead of either leaking it
                    // forever or risking deletion of a later replacement.
                    if (string.IsNullOrWhiteSpace(cloudFile.ETag))
                    {
                        cloudFile = cloudFile with
                        {
                            ETag = $"legacy-{cloudFile.UploadedAt.UtcDateTime.Ticks:x16}-{cloudFile.SizeBytes:x16}",
                        };
                    }

                    _fileIndex[cloudFile.FileId] = cloudFile;
                    _metadataFilePaths[cloudFile.FileId] = file;

                    // Rebuild batch index
                    if (cloudFile.Metadata.TryGetValue("BatchId", out var batchId))
                    {
                        var batchFiles = BatchIndex.GetOrAdd(batchId, _ => new ConcurrentDictionary<string, byte>());
                        _ = batchFiles.TryAdd(cloudFile.FileId, 0);
                    }
                }
            }
            // Intentionally generic: this is best-effort startup metadata loading over every
            // file in the metadata directory; a single corrupt or unreadable metadata file
            // must not abort loading the rest or prevent storage from initializing.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FileStorageLog.MetadataLoadFailed(Logger, ex, file);
            }
        }

        FileStorageLog.MetadataLoaded(Logger, _fileIndex.Count);
    }

    private async Task SaveMetadataAsync(CloudFile cloudFile, CancellationToken cancellationToken)
    {
        var metadataFile = GetMetadataFilePath(cloudFile.FileId);
        var pending = metadataFile + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            var json = JsonSerializer.Serialize(cloudFile, FileStorageJsonContext.Default.CloudFile);
            await File.WriteAllTextAsync(pending, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, metadataFile, overwrite: true);
            if (_metadataFilePaths.TryGetValue(cloudFile.FileId, out var previousMetadataFile)
                && !string.Equals(previousMetadataFile, metadataFile, StringComparison.Ordinal)
                && File.Exists(previousMetadataFile))
            {
                TryDeleteGeneration(previousMetadataFile, cloudFile.FileId);
            }

            _metadataFilePaths[cloudFile.FileId] = metadataFile;
        }
        finally
        {
            TryDeleteGeneration(pending, cloudFile.FileId);
        }
    }

    private string GetMetadataFilePath(string fileId)
    {
        // Deterministic publish flows can use slash-bearing object keys as fileIds.
        // Percent-encode '%' and path/drive delimiters injectively so distinct keys
        // (such as "a/b" and "a_b") never collide while keeping the metadata file flat
        // under _metadataPath so Directory.GetFiles(*.json) still finds it.
        var safeName = fileId
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("/", "%2F", StringComparison.Ordinal)
            .Replace("\\", "%5C", StringComparison.Ordinal)
            .Replace(":", "%3A", StringComparison.Ordinal);

        // Defence-in-depth: resolve and verify containment the same way GetSafeFullPath
        // does for storage paths.
        var candidate = Path.GetFullPath(Path.Join(_metadataPath, $"{safeName}.json"));
        var root = Path.GetFullPath(_metadataPath) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(root, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The resolved metadata path escapes the metadata directory.",
                nameof(fileId));
        }

        return candidate;
    }

    private static void ValidateObjectKeyOverride(string objectKey)
    {
        if (Path.IsPathRooted(objectKey))
        {
            throw new ArgumentException("Object key override must be a relative path.", nameof(objectKey));
        }

        if (objectKey.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException("Object key override contains invalid path characters.", nameof(objectKey));
        }

        var separators = new[] { '/', '\\' };
        var segments = objectKey.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            throw new ArgumentException("Object key override must not contain relative traversal segments.", nameof(objectKey));
        }

        if (segments.Length > 0 && string.Equals(segments[0], ".metadata", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Object key override must not target the reserved '.metadata' directory.", nameof(objectKey));
        }
    }

    private static string GenerateFileId() =>
        Guid.NewGuid().ToString("N");

    private SemaphoreSlim GetMutationLock(string fileId)
    {
        var hash = (uint)StringComparer.Ordinal.GetHashCode(fileId);
        return _mutationLocks[(int)(hash % MutationLockStripeCount)];
    }

    private static string BuildStoragePath(string fileId, string fileName, string? folder)
    {
        var extension = Path.GetExtension(fileName);
        var storageName = $"{fileId}{extension}";

        if (string.IsNullOrWhiteSpace(folder))
        {
            return storageName;
        }

        ValidateFolderPath(folder);

        // folder was just validated above to be relative (not rooted, no ".." segments),
        // so this combine cannot silently drop storageName.
        return Path.Join(folder, storageName);
    }

    private string GetSafeFullPath(string storagePath)
    {
        var combined = Path.GetFullPath(Path.Join(_basePath, storagePath));
        var root = Path.GetFullPath(_basePath) + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(root, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The resolved storage path escapes the base directory.",
                nameof(storagePath));
        }

        var metadataRoot = Path.GetFullPath(_metadataPath);
        var metadataPrefix = metadataRoot + Path.DirectorySeparatorChar;
        if (string.Equals(combined, metadataRoot, StringComparison.OrdinalIgnoreCase)
            || combined.StartsWith(metadataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Storage path must not target the reserved '.metadata' directory.",
                nameof(storagePath));
        }

        return combined;
    }

    private static string ToAbsoluteFileUri(string path)
    {
        var absolutePath = Path.GetFullPath(path);
        return new Uri(absolutePath).AbsoluteUri;
    }

    private static void ValidateFolderPath(string folder)
    {
        if (Path.IsPathRooted(folder))
        {
            throw new ArgumentException("Folder must be a relative path.", nameof(folder));
        }

        if (folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException("Folder contains invalid path characters.", nameof(folder));
        }

        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var segments = folder.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            throw new ArgumentException("Folder must not contain relative traversal segments.", nameof(folder));
        }

        ValidateReservedFolder(folder);
    }

    private static void ValidateReservedFolder(string folder)
    {
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var segments = folder.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0 && string.Equals(segments[0], ".metadata", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Folder must not target the reserved '.metadata' directory.", nameof(folder));
        }
    }
}
