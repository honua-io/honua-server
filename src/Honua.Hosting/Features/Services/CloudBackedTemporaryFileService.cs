// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Services;

internal sealed class CloudBackedTemporaryFileService : ITemporaryFileService, ITemporaryFileOwnerKeyStore, IDisposable
{
    private const string TemporaryFolder = "temporary-files";
    private const string TemporaryPrefix = TemporaryFolder + "/";
    private const string AuthorizedPrincipalMetadataKey = "honua-temp-principal";
    private const string CloudTemporaryQuotaLeaseKey = "temporary-files:cloud-quota";
    private const string QuotaOwnerMetadataKey = "honua-temp-owner";
    private const int MaxParallelMetadataReads = 8;
    private static readonly TimeSpan CloudTemporaryQuotaLeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloudTemporaryQuotaLeaseRetryDelay = TimeSpan.FromMilliseconds(100);

    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/tiff",
        "application/pdf",
        "application/octet-stream"
    };

    private readonly FileSystemTemporaryFileService _localFileService;
    private readonly ICloudFileStorage _cloudFileStorage;
    private readonly TemporaryFileOptions _options;
    private readonly ILogger<CloudBackedTemporaryFileService> _logger;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ISecurityTokenStore _tokens;
    private readonly ILeaseStore? _leases;
    private readonly SemaphoreSlim _cloudWriteGate = new(1, 1);

    // An object's owner and expiry never change, so each is read from storage once.
    private readonly ConcurrentDictionary<string, CloudFile> _storedFiles = new(StringComparer.Ordinal);

    public CloudBackedTemporaryFileService(
        FileSystemTemporaryFileService localFileService,
        ICloudFileStorage cloudFileStorage,
        IOptions<TemporaryFileOptions> options,
        ILogger<CloudBackedTemporaryFileService> logger,
        ISecurityTokenStore tokens,
        IHttpContextAccessor? httpContextAccessor = null,
        ILeaseStore? leases = null)
    {
        _localFileService = localFileService ?? throw new ArgumentNullException(nameof(localFileService));
        _cloudFileStorage = cloudFileStorage ?? throw new ArgumentNullException(nameof(cloudFileStorage));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _httpContextAccessor = httpContextAccessor;
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _leases = leases;
    }

    private bool UseCloudStorage => _cloudFileStorage.Provider != CloudStorageProvider.Local;

    public async Task<string> StoreTemporaryFileAsync(
        byte[] data,
        string contentType,
        TimeSpan? expiration = null,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        principal ??= _httpContextAccessor?.HttpContext?.User;

        if (!UseCloudStorage)
        {
            return await _localFileService.StoreTemporaryFileAsync(
                data,
                contentType,
                expiration,
                principal,
                cancellationToken).ConfigureAwait(false);
        }

        ValidateCloudStorageRequest(data, contentType);
        var principalKey = TemporaryFilePrincipalKey.ResolveForStorage(principal);
        return await StoreCloudCoreAsync(data, contentType, principalKey, expiration, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> StoreTemporaryFileForOwnerAsync(
        TemporaryFileOwnerWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(write.AuthorizedPrincipalKey);

        if (!UseCloudStorage)
        {
            return await _localFileService.StoreTemporaryFileForOwnerAsync(
                write,
                cancellationToken).ConfigureAwait(false);
        }

        ValidateCloudStorageRequest(write.Data, write.ContentType);
        return await StoreCloudCoreAsync(
            write.Data,
            write.ContentType,
            write.AuthorizedPrincipalKey,
            write.Expiration,
            cancellationToken).ConfigureAwait(false);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The acquired lease is disposed by its using declaration and released in the finally block.")]
    private async Task<string> StoreCloudCoreAsync(
        byte[] data,
        string contentType,
        string? principalKey,
        TimeSpan? expiration,
        CancellationToken cancellationToken)
    {
        var quotaOwner = TemporaryFileQuota.OwnerOf(WorkCaller.Current);
        var cloudMetadata = BuildCloudMetadata(principalKey, quotaOwner);

        await _cloudWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var quotaLease = await AcquireCloudQuotaLeaseAsync(cancellationToken).ConfigureAwait(false);
            using var quotaLeaseRenewalCts = quotaLease is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var processingCts = quotaLease is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quotaLease.LeaseLostToken);
            var quotaLeaseRenewalTask = quotaLease is null
                ? Task.CompletedTask
                : quotaLease.MaintainAsync(
                    TimeSpan.FromMilliseconds(CloudTemporaryQuotaLeaseDuration.TotalMilliseconds / 3d),
                    quotaLeaseRenewalCts!.Token);
            var processingToken = processingCts?.Token ?? cancellationToken;

            try
            {
                await EnsureCloudStorageCapacityAsync(
                    new StoredTemporaryFile(quotaOwner, data.Length), processingToken).ConfigureAwait(false);

                var extension = GetFileExtension(contentType);
                var uploadResult = await _cloudFileStorage.UploadAsync(
                    new ByteArrayUploadRequest
                    {
                        Content = data,
                        FileName = $"temporary-file{extension}",
                        ContentType = contentType,
                        TimeToLive = expiration ?? _options.DefaultExpiration,
                        Folder = TemporaryFolder,
                        Metadata = cloudMetadata
                    },
                    processingToken).ConfigureAwait(false);

                if (!uploadResult.Success || uploadResult.File is null)
                {
                    throw new InvalidOperationException(uploadResult.ErrorMessage ?? "Failed to store temporary file in shared storage.");
                }

                await EnsureCloudQuotaLeaseStillHeldAsync(
                    quotaLease,
                    uploadResult.File.FileId,
                    cancellationToken).ConfigureAwait(false);

                string publicToken;
                try
                {
                    publicToken = await CreatePublicTokenAsync(
                        uploadResult.File.FileId,
                        expiration ?? _options.DefaultExpiration,
                        processingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The object is already in shared storage and counts against the temporary
                    // quota. A token that was not published must not leave that object behind.
                    await DeleteOrphanedCloudObjectAsync(uploadResult.File.FileId).ConfigureAwait(false);
                    throw;
                }
                var publicFileName = $"{publicToken}{extension}";
                var baseUrl = _options.BaseUrl ?? "/temp";
                var publicUrl = $"{baseUrl.TrimEnd('/')}/{publicFileName}";
                var provider = _cloudFileStorage.Provider;

                CloudBackedTemporaryFileLog.SharedStorageWriteCompleted(
                    _logger,
                    uploadResult.File.FileId,
                    provider,
                    uploadResult.File.SizeBytes,
                    uploadResult.File.ExpiresAt);

                return publicUrl;
            }
            catch (OperationCanceledException) when (quotaLease?.LeaseLostToken.IsCancellationRequested == true
                                                    && !cancellationToken.IsCancellationRequested)
            {
                throw CreateCloudQuotaLeaseLostException();
            }
            finally
            {
                if (quotaLeaseRenewalCts != null)
                {
                    quotaLeaseRenewalCts.Cancel();
                    await quotaLeaseRenewalTask.ConfigureAwait(false);
                    await quotaLease!.ReleaseAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _cloudWriteGate.Release();
        }
    }

    private async Task EnsureCloudQuotaLeaseStillHeldAsync(
        LeaseHolder? quotaLease,
        string cloudObjectKey,
        CancellationToken cancellationToken)
    {
        if (quotaLease is null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!quotaLease.LeaseLostToken.IsCancellationRequested
            && await quotaLease.TryAcquireOrExtendAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            _ = await _cloudFileStorage.DeleteAsync(cloudObjectKey, CancellationToken.None).ConfigureAwait(false);
        }
        // Intentional: this is best-effort cleanup of an orphaned object after a lost quota
        // lease; the lease-lost exception is thrown below regardless, so a cleanup failure
        // must not mask or replace it — log and continue.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CloudBackedTemporaryFileLog.SharedStorageCleanupAfterLeaseLossFailed(
                _logger,
                cloudObjectKey,
                _cloudFileStorage.Provider,
                ex);
        }

        CloudBackedTemporaryFileLog.SharedWriteRejectedCoordinationLost(_logger);
        throw CreateCloudQuotaLeaseLostException();
    }

    private async Task DeleteOrphanedCloudObjectAsync(string cloudObjectKey)
    {
        try
        {
            _ = await _cloudFileStorage.DeleteAsync(cloudObjectKey, CancellationToken.None).ConfigureAwait(false);
        }
        // Intentional: publication already failed. Cleanup must not replace that exception.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CloudBackedTemporaryFileLog.SharedStorageCleanupAfterLeaseLossFailed(
                _logger,
                cloudObjectKey,
                _cloudFileStorage.Provider,
                ex);
        }
    }

    private TemporaryStorageLimitExceededException CreateCloudQuotaLeaseLostException()
    {
        return new TemporaryStorageLimitExceededException(
            "Temporary file coordination was lost while writing to shared storage. Please retry shortly.",
            _options.StorageFullRetryAfterSeconds);
    }

    public Task<(byte[] data, string contentType)?> GetTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        principal ??= _httpContextAccessor?.HttpContext?.User;
        return UseCloudStorage
            ? ReadCloudAsync(fileId, ownerKey => TemporaryFilePrincipalKey.IsAuthorized(ownerKey, principal), cancellationToken)
            : _localFileService.GetTemporaryFileAsync(fileId, principal, cancellationToken);
    }

    public Task<(byte[] data, string contentType)?> GetOwnedTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => UseCloudStorage
            ? ReadCloudAsync(fileId, ownerKey => TemporaryFilePrincipalKey.IsOwner(ownerKey, principal), cancellationToken)
            : _localFileService.GetOwnedTemporaryFileAsync(fileId, principal, cancellationToken);

    private async Task<(byte[] data, string contentType)?> ReadCloudAsync(
        string fileId,
        Func<string?, bool> mayRead,
        CancellationToken cancellationToken)
    {
        try
        {
            var publicToken = Path.GetFileNameWithoutExtension(fileId);
            if (string.IsNullOrWhiteSpace(publicToken))
            {
                return null;
            }

            var cloudObjectKey = await ResolveCloudObjectKeyAsync(publicToken, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cloudObjectKey))
            {
                return null;
            }

            var metadata = await _cloudFileStorage.GetMetadataAsync(cloudObjectKey, cancellationToken).ConfigureAwait(false);
            if (metadata is null)
            {
                await DeletePublicTokenAsync(publicToken, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            if (metadata.ExpiresAt.HasValue && metadata.ExpiresAt.Value < DateTimeOffset.UtcNow)
            {
                _ = await _cloudFileStorage.DeleteAsync(cloudObjectKey, CancellationToken.None).ConfigureAwait(false);
                await DeletePublicTokenAsync(publicToken, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            _ = TryGetMetadataValue(metadata.Metadata, AuthorizedPrincipalMetadataKey, out var ownerKey);
            if (!mayRead(ownerKey))
            {
                return null;
            }

            var data = await _cloudFileStorage.DownloadBytesAsync(cloudObjectKey, cancellationToken).ConfigureAwait(false);
            if (data is null)
            {
                await DeletePublicTokenAsync(publicToken, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            return (data, metadata.ContentType);
        }
        // Intentional: this is a read-path boundary over a heterogeneous cloud storage SDK
        // (AWS/Azure/GCS); any provider-specific failure resolves to "file not found" rather
        // than leaking provider internals to the caller.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var provider = _cloudFileStorage.Provider;
            CloudBackedTemporaryFileLog.SharedStorageReadFailed(_logger, fileId, provider, ex);
            return null;
        }
    }

    public async Task CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
    {
        if (!UseCloudStorage)
        {
            await _localFileService.CleanupExpiredFilesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        _ = await ListLiveFilesAfterCleanupAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<CloudFile>> ListLiveFilesAfterCleanupAsync(CancellationToken cancellationToken)
    {
        var listed = await _cloudFileStorage
            .ListFilesAsync(TemporaryFolder, int.MaxValue, includeMetadata: false, cancellationToken)
            .ConfigureAwait(false);
        var listedIds = listed.Select(static file => file.FileId).ToHashSet(StringComparer.Ordinal);
        await RememberStoredFilesAsync(listed, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var liveFiles = new List<CloudFile>(listedIds.Count);
        foreach (var (fileId, file) in _storedFiles)
        {
            if (!listedIds.Contains(fileId))
            {
                _storedFiles.TryRemove(fileId, out _);
            }
            else if (file.ExpiresAt > now || file.ExpiresAt is null
                || !await TryDeleteExpiredAsync(fileId, cancellationToken).ConfigureAwait(false))
            {
                liveFiles.Add(file);
            }
        }

        return liveFiles;
    }

    // A listing that already carries the stored expiry (and with it the stored metadata) is
    // remembered as listed; only entries listed without it are read one by one.
    private Task RememberStoredFilesAsync(IReadOnlyList<CloudFile> listed, CancellationToken cancellationToken)
    {
        var unknown = listed.Where(file => !_storedFiles.ContainsKey(file.FileId)).ToList();
        foreach (var file in unknown.Where(static file => file.ExpiresAt is not null))
        {
            _storedFiles[file.FileId] = file;
        }

        return Parallel.ForEachAsync(
            unknown.Where(static file => file.ExpiresAt is null).Select(static file => file.FileId),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelMetadataReads, CancellationToken = cancellationToken },
            async (fileId, token) =>
            {
                if (await _cloudFileStorage.GetMetadataAsync(fileId, token).ConfigureAwait(false) is { } file)
                {
                    _storedFiles[fileId] = file;
                }
            });
    }

    private async Task<bool> TryDeleteExpiredAsync(string fileId, CancellationToken cancellationToken)
    {
        try
        {
            return await _cloudFileStorage.DeleteAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        // Intentional: an object that cannot be deleted now still counts as stored and is retried
        // by the next write or scheduled pass.
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            CloudBackedTemporaryFileLog.SharedStorageCleanupFailed(
                _logger,
                _cloudFileStorage.Provider,
                TemporaryPrefix,
                ex);
            return false;
        }
    }

    private void ValidateCloudStorageRequest(byte[] data, string contentType)
    {
        if (data.Length > _options.MaxFileSizeBytes)
        {
            throw new InvalidOperationException($"File size {data.Length} exceeds maximum allowed size {_options.MaxFileSizeBytes}");
        }

        if (!AllowedContentTypes.Contains(contentType))
        {
            throw new InvalidOperationException($"Content type '{contentType}' is not allowed. Allowed types: {string.Join(", ", AllowedContentTypes)}");
        }
    }

    private async Task EnsureCloudStorageCapacityAsync(StoredTemporaryFile incoming, CancellationToken cancellationToken)
    {
        List<CloudFile> liveFiles;
        try
        {
            liveFiles = await ListLiveFilesAfterCleanupAsync(cancellationToken).ConfigureAwait(false);
        }
        // Intentional: the capacity check is best-effort admission control; a failure to
        // even perform the check must not block the write it is guarding, so it is logged
        // and the write proceeds unconstrained.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CloudBackedTemporaryFileLog.SharedStorageCapacityCheckFailed(
                _logger,
                _cloudFileStorage.Provider,
                TemporaryPrefix,
                ex);
            return;
        }

        try
        {
            TemporaryFileQuota.EnsureCapacity(liveFiles.Select(ToStoredFile), incoming, _options);
        }
        catch (TemporaryStorageLimitExceededException ex)
        {
            CloudBackedTemporaryFileLog.SharedStorageWriteRefused(_logger, _cloudFileStorage.Provider, ex.Message);
            throw;
        }
    }

    private static StoredTemporaryFile ToStoredFile(CloudFile file)
    {
        TryGetMetadataValue(file.Metadata, QuotaOwnerMetadataKey, out var owner);
        return new StoredTemporaryFile(owner, file.SizeBytes);
    }

    private static ImmutableDictionary<string, string> BuildCloudMetadata(string? principalKey, string? quotaOwner)
    {
        var metadata = ImmutableDictionary<string, string>.Empty;
        if (quotaOwner is not null)
        {
            metadata = metadata.Add(QuotaOwnerMetadataKey, quotaOwner);
        }

        return string.IsNullOrWhiteSpace(principalKey)
            ? metadata
            : metadata.Add(AuthorizedPrincipalMetadataKey, principalKey);
    }

    private static bool TryGetMetadataValue(ImmutableDictionary<string, string> metadata, string key, out string? value)
    {
        if (metadata.TryGetValue(key, out var directValue))
        {
            value = directValue;
            return true;
        }

        foreach (var pair in metadata.Where(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            value = pair.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static string GetFileExtension(string contentType)
    {
        return contentType.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/tiff" => ".tif",
            "application/pdf" => ".pdf",
            _ => string.Empty
        };
    }

    // Every node resolves the public token through the shared token store, so a URL issued by one
    // node downloads from any other. A token that cannot be recorded is never handed out.
    private async Task<string> CreatePublicTokenAsync(
        string cloudObjectKey,
        TimeSpan retention,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The public id is opaque. It is never a client-decodable object key.
        var publicToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        try
        {
            await _tokens.StoreAsync(
                TemporaryFileToken(publicToken),
                Encoding.UTF8.GetBytes(cloudObjectKey),
                retention,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            CloudBackedTemporaryFileLog.SharedWriteRejectedCoordinationUnavailable(_logger, storeFailure);
            throw new TemporaryStorageLimitExceededException(
                "Temporary file coordination is currently unavailable. Please retry shortly.",
                _options.StorageFullRetryAfterSeconds);
        }

        return publicToken;
    }

    private async Task<string?> ResolveCloudObjectKeyAsync(string publicToken, CancellationToken cancellationToken)
    {
        var stored = await _tokens.FindAsync(TemporaryFileToken(publicToken), cancellationToken).ConfigureAwait(false);
        return stored is not null && TryAcceptIssuedObjectKey(Encoding.UTF8.GetString(stored.Payload), out var objectKey)
            ? objectKey
            : null;
    }

    private static bool TryAcceptIssuedObjectKey(string? objectKey, out string accepted)
    {
        if (!string.IsNullOrWhiteSpace(objectKey) && IsProviderGeneratedTemporaryObjectKey(objectKey))
        {
            accepted = objectKey;
            return true;
        }

        accepted = string.Empty;
        return false;
    }

    // The quota is a lease row, so one node at a time measures and writes the shared temporary folder.
    private async Task<LeaseHolder?> AcquireCloudQuotaLeaseAsync(CancellationToken cancellationToken)
    {
        if (_leases is null)
        {
            CloudBackedTemporaryFileLog.SharedWriteRejectedCoordinationRequired(_logger);
            throw new TemporaryStorageLimitExceededException(
                "Temporary file coordination requires the system database when using shared cloud storage.",
                _options.StorageFullRetryAfterSeconds);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var quotaLease = new LeaseHolder(_leases, CloudTemporaryQuotaLeaseKey, CloudTemporaryQuotaLeaseDuration);
            if (await quotaLease.TryAcquireOrExtendAsync(cancellationToken).ConfigureAwait(false))
            {
                return quotaLease;
            }

            quotaLease.Dispose();
            await Task.Delay(CloudTemporaryQuotaLeaseRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task DeletePublicTokenAsync(string publicToken, CancellationToken cancellationToken)
        => _tokens.RevokeAsync(TemporaryFileToken(publicToken), cancellationToken);

    private static SecurityTokenKey TemporaryFileToken(string publicToken)
        => new(SecurityTokenKind.TemporaryFile, publicToken);

    private static bool IsProviderGeneratedTemporaryObjectKey(string objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey) ||
            objectKey.Contains('%', StringComparison.Ordinal) ||
            objectKey.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = objectKey.Split('/');
        if (segments.Length < 2 ||
            !string.Equals(segments[^2], TemporaryFolder, StringComparison.Ordinal) ||
            !IsProviderGeneratedTemporaryFileName(segments[^1]))
        {
            return false;
        }

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!IsSafeObjectKeySegment(segments[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeObjectKeySegment(string segment)
    {
        return segment.Length > 0 &&
            segment != "." &&
            segment != ".." &&
            !segment.Contains("..", StringComparison.Ordinal);
    }

    private static bool IsProviderGeneratedTemporaryFileName(string fileName)
    {
        const int fileIdLength = 32;
        if (fileName.Length < fileIdLength || !IsLowerHex(fileName.AsSpan(0, fileIdLength)))
        {
            return false;
        }

        if (fileName.Length == fileIdLength)
        {
            return true;
        }

        return fileName[fileIdLength..] is ".png" or ".jpg" or ".gif" or ".tif" or ".pdf";
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var character in value)
        {
            var isDigit = character is >= '0' and <= '9';
            var isLowerHexLetter = character is >= 'a' and <= 'f';
            if (!isDigit && !isLowerHexLetter)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        _cloudWriteGate.Dispose();
    }
}
