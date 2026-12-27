// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Internal;
using Microsoft.Extensions.Options;

namespace Honua.FileStorage;

internal sealed class AzureBlobFileStorage : CloudFileStorageBase
{
    private readonly TimeSpan _signedUrlLifetime;

    private readonly AzureBlobOptions _options;
    private readonly BlobContainerClient _containerClient;

    internal readonly record struct AzureBlobStorageDependencies(
        IOptions<CloudStorageOptions> Options,
        ILogger<AzureBlobFileStorage> Logger,
        IUploadProgressStore ProgressStore);

    public AzureBlobFileStorage(
        IOptions<CloudStorageOptions> options,
        ILogger<AzureBlobFileStorage> logger,
        IUploadProgressStore progressStore)
        : this(new AzureBlobStorageDependencies(options, logger, progressStore), containerClient: null)
    {
    }

    internal AzureBlobFileStorage(
        AzureBlobStorageDependencies dependencies,
        BlobContainerClient? containerClient)
        : base(dependencies.Logger, dependencies.ProgressStore)
    {
        ArgumentNullException.ThrowIfNull(dependencies.Options);

        var resolved = dependencies.Options.Value ?? throw new ArgumentNullException(nameof(dependencies));
        _signedUrlLifetime = resolved.SignedUrlLifetime;
        DeleteProtectedFolders = NormalizeFolders(resolved.DeleteProtectedFolders);
        _options = resolved.AzureBlob ?? throw new InvalidOperationException("Azure Blob options are not configured.");

        if (containerClient is null && string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("Azure Blob connection string is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.ContainerName))
        {
            throw new InvalidOperationException("Azure Blob container name is required.");
        }

        _containerClient = containerClient ?? new BlobContainerClient(_options.ConnectionString, _options.ContainerName);
    }

    public override CloudStorageProvider Provider => CloudStorageProvider.AzureBlob;

    public override string? ObjectKeyPrefix => CloudStoragePath.BuildPrefix(folder: null, _options.BlobPrefix?.Trim().Trim('/'));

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
        ValidateUploadRequest(request, conditional, expectedETag);
        var stopwatch = Stopwatch.StartNew();
        var uploadId = request.UploadId;
        var (linkedCancellationSource, totalBytes, initialProgress) = await BeginUploadAsync(request, cancellationToken);
        SerializedUploadProgressWriter? progressWriter = null;

        try
        {
            await _containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

            var objectKey = !string.IsNullOrWhiteSpace(request.ObjectKeyOverride)
                ? request.ObjectKeyOverride
                : CloudStoragePath.BuildObjectKey(
                    CloudStoragePath.GenerateFileId(),
                    request.FileName,
                    request.Folder,
                    _options.BlobPrefix);

            var uploadedAt = DateTimeOffset.UtcNow;
            var expiresAt = request.TimeToLive.HasValue
                ? uploadedAt.Add(request.TimeToLive.Value)
                : (DateTimeOffset?)null;

            var metadata = CloudStorageMetadata.BuildMetadata(request.Metadata, request.FileName, expiresAt);
            var blobClient = _containerClient.GetBlobClient(objectKey);

            var uploadOptions = new BlobUploadOptions
            {
                Metadata = metadata,
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = request.ContentType,
                    ContentEncoding = request.ContentEncoding,
                    CacheControl = StoredObjectCacheControl.For(request.CachePolicy)
                },
                Conditions = conditional
                    ? expectedETag is null
                        ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                        : new BlobRequestConditions { IfMatch = new ETag(expectedETag) }
                    : null
            };

            if (request.Progress != null)
            {
                var writer = CreateProgressWriter(uploadId);
                progressWriter = writer;
                var lastProgressUpdate = DateTimeOffset.UtcNow;
                uploadOptions.ProgressHandler = new Progress<long>(bytesTransferred =>
                {
                    var now = DateTimeOffset.UtcNow;
                    if (now - lastProgressUpdate < TimeSpan.FromMilliseconds(100) && bytesTransferred < totalBytes)
                    {
                        return;
                    }

                    var progress = new UploadProgress
                    {
                        TenantId = request.TenantId,
                        UploadId = uploadId,
                        Status = OperationStatus.Processing,
                        BytesUploaded = bytesTransferred,
                        TotalBytes = totalBytes,
                        FileName = request.FileName,
                        ContentType = request.ContentType,
                        StartedAt = initialProgress.StartedAt,
                        CurrentPhase = "Uploading"
                    };

                    writer.Report(progress);
                    ReportProgressToCaller(request.Progress, uploadId, progress);
                    lastProgressUpdate = now;
                });
            }

            var uploadResponse = await blobClient.UploadAsync(request.Content, uploadOptions, linkedCancellationSource.Token);

            var sizeBytes = await ResolveSizeAsync(blobClient, request, cancellationToken);
            var cloudFile = new CloudFile
            {
                FileId = objectKey,
                FileName = request.FileName,
                StoragePath = objectKey,
                ContentType = request.ContentType,
                SizeBytes = sizeBytes,
                UploadedAt = uploadedAt,
                ExpiresAt = expiresAt,
                ContentHash = null,
                ETag = uploadResponse.Value.ETag.ToString(),
                CacheControl = StoredObjectCacheControl.For(request.CachePolicy),
                Metadata = request.Metadata,
                Provider = CloudStorageProvider.AzureBlob
            };

            var completedProgress = new UploadProgress
            {
                TenantId = request.TenantId,
                UploadId = uploadId,
                Status = OperationStatus.Completed,
                BytesUploaded = sizeBytes,
                TotalBytes = totalBytes,
                FileName = request.FileName,
                ContentType = request.ContentType,
                CloudFileId = objectKey,
                StartedAt = initialProgress.StartedAt,
                CompletedAt = uploadedAt,
                CurrentPhase = "Upload completed"
            };
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            await TrySetUploadProgressAsync(uploadId, completedProgress, TimeSpan.FromHours(1), cancellationToken);
            ReportProgressToCaller(request.Progress, uploadId, completedProgress);

            stopwatch.Stop();
            FileStorageLog.FileUploaded(Logger, request.FileName, sizeBytes, objectKey, stopwatch.ElapsedMilliseconds);

            return UploadResult.CreateSuccess(cloudFile, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (linkedCancellationSource.Token.IsCancellationRequested)
        {
            stopwatch.Stop();
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            await ReportCancelledUploadAsync(uploadId, request, totalBytes, initialProgress.StartedAt);
            throw;
        }
        catch (ArgumentException ex)
        {
            var (progressMessage, resultMessage) = ResolveArgumentFailureMessages(ex);
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            return await ReportFailedUploadAsync(
                uploadId,
                request,
                stopwatch,
                totalBytes,
                initialProgress.StartedAt,
                ex,
                progressMessage,
                resultMessage);
        }
        // Intentionally generic: this boundary must convert any failure from the Azure
        // SDK, the local progress writer, or an unexpected bug into a reported failed
        // upload rather than letting it propagate; the exception is logged via
        // ReportFailedUploadAsync -> FileStorageLog.FileUploadFailed.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (progressWriter != null)
            {
                await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
            }

            return await ReportFailedUploadAsync(
                uploadId,
                request,
                stopwatch,
                totalBytes,
                initialProgress.StartedAt,
                ex,
                "File upload failed",
                "File upload failed.");
        }
        finally
        {
            // Only dispose the linked CTS when this code path successfully removes it
            // from the shared dictionary (transfer of ownership). If the cancel path
            // already removed it and is between TryRemove and CancelAsync, disposing
            // here would cause ObjectDisposedException on the cancel path's CancelAsync
            // call. The cancel path is responsible for disposing when it removes the CTS.
            // Not a `using` statement: the CTS is not owned/created in this scope, it is
            // conditionally reclaimed from a shared dictionary via TryRemove.
            if (UploadCancellationTokens.TryRemove(uploadId, out var removedSource))
            {
                DeferredDisposal.Dispose(removedSource);
            }
        }
    }

    public override Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
        => DownloadCoreAsync(fileId, expectedETag: null, cancellationToken);

    public override Task<Stream?> DownloadIfMatchAsync(string fileId, string expectedETag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        return DownloadCoreAsync(fileId, expectedETag, cancellationToken);
    }

    protected override bool IsAccessDenied(Exception exception) => IsAccessDeniedFailure(exception);

    internal static bool IsAccessDeniedFailure(Exception exception)
        => exception is RequestFailedException { Status: 403 };

    private async Task<Stream?> DownloadCoreAsync(string fileId, string? expectedETag, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        try
        {
            var blobClient = _containerClient.GetBlobClient(fileId);
            var response = await blobClient.DownloadStreamingAsync(new BlobDownloadOptions
            {
                Conditions = expectedETag is null ? null : new BlobRequestConditions { IfMatch = new ETag(expectedETag) }
            }, cancellationToken);
            // Wrap the content stream so that disposing it also disposes the BlobDownloadStreamingResult
            return new BlobDownloadStream(response.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            throw new CloudFileRevisionChangedException();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public override async Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        if (RefusesBlobDelete(fileId))
        {
            return false;
        }

        var blobClient = _containerClient.GetBlobClient(fileId);
        var deleted = await blobClient.DeleteIfExistsAsync(cancellationToken: cancellationToken);
        if (deleted.Value)
        {
            FileStorageLog.FileDeleted(Logger, fileId);
        }

        return deleted.Value;
    }

    public override async Task<bool> DeleteIfMatchAsync(
        string fileId,
        string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        if (RefusesBlobDelete(fileId))
        {
            return false;
        }

        try
        {
            var blobClient = _containerClient.GetBlobClient(fileId);
            var deleted = await blobClient.DeleteIfExistsAsync(
                conditions: new BlobRequestConditions { IfMatch = new ETag(expectedETag) },
                cancellationToken: cancellationToken);
            if (deleted.Value)
            {
                FileStorageLog.FileDeleted(Logger, fileId);
            }

            return deleted.Value;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }
    }

    public override async Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        try
        {
            var blobClient = _containerClient.GetBlobClient(fileId);
            var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            var metadata = properties.Value.Metadata;
            var fileName = CloudStorageMetadata.GetFileName(metadata) ?? CloudStoragePath.GetFileNameFromKey(fileId);
            var expiresAt = CloudStorageMetadata.GetExpiresAt(metadata);

            return new CloudFile
            {
                FileId = fileId,
                FileName = fileName,
                StoragePath = fileId,
                ContentType = properties.Value.ContentType ?? "application/octet-stream",
                SizeBytes = properties.Value.ContentLength,
                UploadedAt = properties.Value.LastModified,
                ExpiresAt = expiresAt,
                ContentHash = null,
                ETag = properties.Value.ETag.ToString(),
                Metadata = CloudStorageMetadata.ExtractUserMetadata(metadata),
                Provider = CloudStorageProvider.AzureBlob
            };
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public override async Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        var blobClient = _containerClient.GetBlobClient(fileId);
        var exists = await blobClient.ExistsAsync(cancellationToken);
        return exists.Value;
    }

    public override async Task<IReadOnlyList<CloudFile>> ListFilesAsync(
        string? folder = null,
        int maxResults = 1000,
        bool includeMetadata = true,
        CancellationToken cancellationToken = default)
    {
        // The Azure list API returns blob metadata inline in a single paged enumeration when
        // BlobTraits.Metadata is requested, so populating the full CloudFile costs no extra round
        // trips. includeMetadata is therefore accepted for interface parity but always honoured.
        _ = includeMetadata;
        if (maxResults <= 0)
        {
            return [];
        }

        var prefix = CloudStoragePath.BuildPrefix(folder, _options.BlobPrefix);
        var results = new List<CloudFile>();

        await foreach (var blobItem in _containerClient.GetBlobsAsync(
                           BlobTraits.Metadata,
                           BlobStates.None,
                           prefix,
                           cancellationToken))
        {
            var metadata = blobItem.Metadata ?? new Dictionary<string, string>();
            var fileName = CloudStorageMetadata.GetFileName(metadata) ?? CloudStoragePath.GetFileNameFromKey(blobItem.Name);
            var expiresAt = CloudStorageMetadata.GetExpiresAt(metadata);

            results.Add(new CloudFile
            {
                FileId = blobItem.Name,
                FileName = fileName,
                StoragePath = blobItem.Name,
                ContentType = blobItem.Properties.ContentType ?? "application/octet-stream",
                SizeBytes = blobItem.Properties.ContentLength ?? 0,
                UploadedAt = blobItem.Properties.LastModified ?? DateTimeOffset.UtcNow,
                ExpiresAt = expiresAt,
                ContentHash = null,
                Metadata = CloudStorageMetadata.ExtractUserMetadata(metadata),
                Provider = CloudStorageProvider.AzureBlob
            });

            if (results.Count >= maxResults)
            {
                break;
            }
        }

        return results;
    }

    public override async Task<string?> GetPresignedUrlAsync(
        string fileId,
        TimeSpan? expiresIn = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        var blobClient = _containerClient.GetBlobClient(fileId);
        if (!blobClient.CanGenerateSasUri)
        {
            return null;
        }

        var exists = await blobClient.ExistsAsync(cancellationToken);
        if (!exists.Value)
        {
            return null;
        }

        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = _options.ContainerName,
            BlobName = fileId,
            Resource = "b",
            ExpiresOn = DateTimeOffset.UtcNow.Add(expiresIn ?? _signedUrlLifetime)
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Read);

        return blobClient.GenerateSasUri(sasBuilder).ToString();
    }

    public override Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(
        string fileName,
        string contentType,
        TimeSpan? expiresIn = null,
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePresignedUploadArguments(fileName, contentType, cancellationToken);

        var objectKey = CloudStoragePath.BuildObjectKey(
            CloudStoragePath.GenerateFileId(),
            fileName,
            folder,
            _options.BlobPrefix);

        var blobClient = _containerClient.GetBlobClient(objectKey);
        if (!blobClient.CanGenerateSasUri)
        {
            return Task.FromResult<(string Url, string FileId)?>(null);
        }

        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = _options.ContainerName,
            BlobName = objectKey,
            Resource = "b",
            ExpiresOn = DateTimeOffset.UtcNow.Add(expiresIn ?? _signedUrlLifetime)
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Create | BlobSasPermissions.Write);

        var url = blobClient.GenerateSasUri(sasBuilder).ToString();
        return Task.FromResult<(string Url, string FileId)?>((url, objectKey));
    }

    public override async Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var prefix = CloudStoragePath.BuildPrefix(null, _options.BlobPrefix?.Trim().Trim('/'));
        var cleanedCount = 0;

        await foreach (var blobItem in _containerClient.GetBlobsAsync(
                           BlobTraits.Metadata,
                           BlobStates.None,
                           prefix,
                           cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expiresAt = CloudStorageMetadata.GetExpiresAt(blobItem.Metadata);
            if (expiresAt.HasValue && expiresAt.Value <= now)
            {
                if (RefusesBlobDelete(blobItem.Name))
                {
                    continue;
                }

                var blobClient = _containerClient.GetBlobClient(blobItem.Name);
                var deleted = await blobClient.DeleteIfExistsAsync(cancellationToken: cancellationToken);
                if (deleted.Value)
                {
                    cleanedCount++;
                }
            }
        }

        if (cleanedCount > 0)
        {
            FileStorageLog.ExpiredFilesCleaned(Logger, cleanedCount);
        }

        return cleanedCount;
    }

    private static async Task<long> ResolveSizeAsync(
        BlobClient blobClient,
        FileUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.SizeBytes.HasValue)
        {
            return request.SizeBytes.Value;
        }

        if (request.Content.CanSeek)
        {
            return request.Content.Length;
        }

        try
        {
            var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            return properties.Value.ContentLength;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return 0;
        }
    }

    protected override async Task<int> DeleteByPrefixAsync(string batchId, CancellationToken cancellationToken)
    {
        var prefix = CloudStoragePath.BuildPrefix(batchId, _options.BlobPrefix?.Trim().Trim('/'));
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return 0;
        }

        var deletedCount = 0;
        await foreach (var blobItem in _containerClient.GetBlobsAsync(
                           BlobTraits.None,
                           BlobStates.None,
                           prefix,
                           cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RefusesBlobDelete(blobItem.Name))
            {
                continue;
            }

            var blobClient = _containerClient.GetBlobClient(blobItem.Name);
            var deleted = await blobClient.DeleteIfExistsAsync(cancellationToken: cancellationToken);
            if (deleted.Value)
            {
                deletedCount++;
            }
        }

        if (deletedCount > 0)
        {
            FileStorageLog.BatchDeleted(Logger, batchId, deletedCount);
        }

        return deletedCount;
    }

    protected override async Task<bool> DeleteBatchFileAsync(string fileId, CancellationToken cancellationToken)
    {
        try
        {
            return await DeleteAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            FileStorageLog.FileDeleteFailed(Logger, ex, fileId);
            return false;
        }
    }

    private bool RefusesBlobDelete(string fileId)
    {
        if (RefusesDelete(fileId))
        {
            return true;
        }

        var prefix = ObjectKeyPrefix;
        if (string.IsNullOrEmpty(prefix))
        {
            return false;
        }

        var trimmed = fileId.TrimStart('/');
        return trimmed.StartsWith(prefix, StringComparison.Ordinal)
            && RefusesDelete(trimmed[prefix.Length..]);
    }
}
