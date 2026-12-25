// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Services;

public interface ITemporaryFileService
{
    Task<string> StoreTemporaryFileAsync(
        byte[] data,
        string contentType,
        TimeSpan? expiration = null,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<(byte[] data, string contentType)?> GetTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    // Only a file stored for this caller: null for one stored without an owner, which GetTemporaryFileAsync serves to anyone.
    Task<(byte[] data, string contentType)?> GetOwnedTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default);

    Task CleanupExpiredFilesAsync(CancellationToken cancellationToken = default);
}

internal readonly record struct TemporaryFileOwnerWrite(
    byte[] Data,
    string ContentType,
    string AuthorizedPrincipalKey,
    TimeSpan? Expiration = null);

internal interface ITemporaryFileOwnerKeyStore
{
    Task<string> StoreTemporaryFileForOwnerAsync(
        TemporaryFileOwnerWrite write,
        CancellationToken cancellationToken = default);
}

public sealed class TemporaryFileOptions
{
    public const string SectionName = "TemporaryFiles";

    // Safe Path.Combine: both segments are compile-time/runtime-fixed (Path.GetTempPath()
    // and a literal), never user input, so the second segment can never be rooted.
    public string StorageDirectory { get; set; } = Path.Join(Path.GetTempPath(), "honua-temp");

    public TimeSpan DefaultExpiration { get; set; } = TimeSpan.FromHours(1);

    public long MaxFileSizeBytes { get; set; } = 50 * 1024 * 1024; // 50 MB

    public long MaxTotalStorageBytes { get; set; } = 500 * 1024 * 1024; // 500 MB

    public int MaxFileCount { get; set; } = 5000;

    public int StorageFullRetryAfterSeconds { get; set; } = 60;

    public string? BaseUrl { get; set; }
}

internal sealed class TemporaryStorageLimitExceededException : InvalidOperationException
{
    public TemporaryStorageLimitExceededException(string message, int? retryAfterSeconds = null)
        : base(message)
    {
        RetryAfterSeconds = retryAfterSeconds;
    }

    public int? RetryAfterSeconds { get; }
}

internal sealed partial class FileSystemTemporaryFileService : ITemporaryFileService, ITemporaryFileOwnerKeyStore, IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SharedWriteGates = new(StringComparer.Ordinal);
    private static readonly TimeSpan OrphanDataFileSweepAge = TimeSpan.FromMinutes(1);
    private static readonly HashSet<string> _allowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/tiff",
        "application/pdf",
        "application/octet-stream"
    };

    private static readonly string[] _allowedExtensions = [".png", ".jpg", ".jpeg", ".gif", ".tiff", ".tif", ".pdf", ""];

    private readonly TemporaryFileOptions _options;
    private readonly ILogger<FileSystemTemporaryFileService> _logger;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly SemaphoreSlim _writeGate;

    public FileSystemTemporaryFileService(
        IOptions<TemporaryFileOptions> options,
        ILogger<FileSystemTemporaryFileService> logger,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _httpContextAccessor = httpContextAccessor;
        _writeGate = SharedWriteGates.GetOrAdd(
            Path.GetFullPath(_options.StorageDirectory),
            static _ => new SemaphoreSlim(1, 1));

        // Owner-only, and refused when another user owns it: a foreign owner could replace or
        // remove stored files and their metadata. The container image ships it 0750 for the
        // service user.
        PrivateTempFile.CreateOrClaimDirectory(_options.StorageDirectory);
    }

    public async Task<string> StoreTemporaryFileAsync(
        byte[] data,
        string contentType,
        TimeSpan? expiration = null,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        principal ??= _httpContextAccessor?.HttpContext?.User;
        ValidateStorageRequest(data, contentType);
        var authorizedPrincipalKey = TemporaryFilePrincipalKey.ResolveForStorage(principal);
        return await StoreCoreAsync(data, contentType, authorizedPrincipalKey, expiration, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> StoreTemporaryFileForOwnerAsync(
        TemporaryFileOwnerWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(write.AuthorizedPrincipalKey);
        ValidateStorageRequest(write.Data, write.ContentType);
        return await StoreCoreAsync(
            write.Data,
            write.ContentType,
            write.AuthorizedPrincipalKey,
            write.Expiration,
            cancellationToken).ConfigureAwait(false);
    }

    private void ValidateStorageRequest(byte[] data, string contentType)
    {
        if (data.Length > _options.MaxFileSizeBytes)
        {
            throw new InvalidOperationException($"File size {data.Length} exceeds maximum allowed size {_options.MaxFileSizeBytes}");
        }

        if (!_allowedContentTypes.Contains(contentType))
        {
            throw new InvalidOperationException($"Content type '{contentType}' is not allowed. Allowed types: {string.Join(", ", _allowedContentTypes)}");
        }
    }

    private async Task<string> StoreCoreAsync(
        byte[] data,
        string contentType,
        string? authorizedPrincipalKey,
        TimeSpan? expiration,
        CancellationToken cancellationToken)
    {
        var quotaOwner = TemporaryFileQuota.OwnerOf(WorkCaller.Current);

        var fileId = Guid.NewGuid().ToString("N");
        var extension = GetFileExtension(contentType);
        var fileName = $"{fileId}{extension}";
        // Safe Path.Combine: fileName is derived from a server-generated Guid plus a
        // fixed extension lookup, never from caller input, so it can never be rooted.
        var filePath = Path.Join(_options.StorageDirectory, fileName);

        var expirationTime = DateTimeOffset.UtcNow.Add(expiration ?? _options.DefaultExpiration);
        var metadataPath = Path.Join(_options.StorageDirectory, $"{fileId}.meta");

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var liveFiles = await CleanupExpiredFilesInternalAsync(cancellationToken).ConfigureAwait(false);
            TemporaryFileQuota.EnsureCapacity(liveFiles, new StoredTemporaryFile(quotaOwner, data.Length), _options);

            // Write file data
            await WriteOwnerOnlyAsync(filePath, data, cancellationToken).ConfigureAwait(false);

            // Write metadata file
            var metadataObj = new TemporaryFileMetadata
            {
                ContentType = contentType,
                ExpiresAt = expirationTime,
                OriginalSize = data.Length,
                CreatedAt = DateTimeOffset.UtcNow,
                AuthorizedPrincipalKey = authorizedPrincipalKey,
                QuotaOwner = quotaOwner
            };
            var metadata = System.Text.Json.JsonSerializer.Serialize(metadataObj, TemporaryFileMetadataJsonContext.Default.TemporaryFileMetadata);
            await WriteOwnerOnlyAsync(metadataPath, System.Text.Encoding.UTF8.GetBytes(metadata), cancellationToken).ConfigureAwait(false);

            // Generate public URL
            var baseUrl = _options.BaseUrl ?? "/temp";
            var publicUrl = $"{baseUrl.TrimEnd('/')}/{fileName}";

            LogTemporaryFileStored(_logger, fileId, data.Length, expirationTime);

            return publicUrl;
        }
        catch (TemporaryStorageLimitExceededException ex)
        {
            LogTemporaryStorageRefused(_logger, ex.Message);
            throw;
        }
        // Intentional: catches broadly so a partially-written file/metadata pair is always
        // cleaned up (any exception type from the write path) before rethrowing unchanged.
        catch (Exception ex)
        {
            await DeleteFileAndMetadataAsync(fileId).ConfigureAwait(false);
            LogStoreFileFailed(_logger, fileId, ex);
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<(byte[] data, string contentType)?> GetTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
        => ReadAsync(fileId, ownerKey => TemporaryFilePrincipalKey.IsAuthorized(ownerKey, principal), cancellationToken);

    public Task<(byte[] data, string contentType)?> GetOwnedTemporaryFileAsync(
        string fileId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => ReadAsync(fileId, ownerKey => TemporaryFilePrincipalKey.IsOwner(ownerKey, principal), cancellationToken);

    private async Task<(byte[] data, string contentType)?> ReadAsync(
        string fileId,
        Func<string?, bool> mayRead,
        CancellationToken cancellationToken)
    {
        try
        {
            // Parse file ID from path if needed
            var actualFileId = Path.GetFileNameWithoutExtension(fileId);

            // Validate file ID is a hex GUID (strict format from StoreTemporaryFileAsync)
            if (actualFileId.Length != 32 || !actualFileId.All(c => char.IsAsciiHexDigit(c)))
            {
                return null;
            }

            // Safe Path.Combine: actualFileId was validated above as exactly 32 ASCII hex
            // digits (no path separators possible), so it can never be rooted; the
            // resolved-path check below is additional defense-in-depth.
            var resolvedBase = Path.GetFullPath(_options.StorageDirectory);
            var resolvedMeta = Path.GetFullPath(Path.Join(_options.StorageDirectory, $"{actualFileId}.meta"));
            if (!resolvedMeta.StartsWith(resolvedBase, StringComparison.Ordinal))
            {
                return null;
            }

            var metadataPath = Path.Join(_options.StorageDirectory, $"{actualFileId}.meta");
            if (!File.Exists(metadataPath))
            {
                return null;
            }

            // Read and check metadata
            var metadataJson = await File.ReadAllTextAsync(metadataPath, cancellationToken);
            var metadata = System.Text.Json.JsonSerializer.Deserialize(
                metadataJson,
                TemporaryFileMetadataJsonContext.Default.TemporaryFileMetadata);

            if (metadata is null)
            {
                await DeleteFileAndMetadataAsync(actualFileId).ConfigureAwait(false);
                return null;
            }

            if (metadata.ExpiresAt < DateTimeOffset.UtcNow)
            {
                // File has expired, clean it up
                await DeleteFileAndMetadataAsync(actualFileId).ConfigureAwait(false);
                return null;
            }

            if (!mayRead(metadata.AuthorizedPrincipalKey))
            {
                return null;
            }

            // Find the actual file (try different extensions)
            var possibleExtensions = _allowedExtensions;
            string? filePath = null;

            foreach (var ext in possibleExtensions)
            {
                // Safe Path.Combine: actualFileId is the same validated 32-hex-digit value
                // checked above; ext comes from the fixed _allowedExtensions set, not caller
                // input.
                var testPath = Path.Join(_options.StorageDirectory, $"{actualFileId}{ext}");
                // Defense-in-depth: verify data file path also stays within storage directory
                var resolvedData = Path.GetFullPath(testPath);
                if (!resolvedData.StartsWith(resolvedBase, StringComparison.Ordinal))
                {
                    return null;
                }

                if (File.Exists(testPath))
                {
                    filePath = testPath;
                    break;
                }
            }

            if (filePath == null)
            {
                return null;
            }

            // Read file data
            var data = await File.ReadAllBytesAsync(filePath, cancellationToken);
            return (data, metadata.ContentType ?? "application/octet-stream");
        }
        // Intentional: this is the temporary-file read boundary; any I/O or deserialization
        // failure resolves to "not found" rather than leaking filesystem details to the
        // caller.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRetrieveFileFailed(_logger, fileId, ex);
            return null;
        }
    }

    public async Task CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CleanupExpiredFilesInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<List<StoredTemporaryFile>> CleanupExpiredFilesInternalAsync(CancellationToken cancellationToken)
    {
        var liveFiles = new List<StoredTemporaryFile>();
        try
        {
            var metadataFiles = Directory.GetFiles(_options.StorageDirectory, "*.meta");
            var dataFiles = Directory.EnumerateFiles(_options.StorageDirectory)
                .Where(path => !string.Equals(Path.GetExtension(path), ".meta", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var now = DateTimeOffset.UtcNow;
            var cleanedCount = 0;

            foreach (var metadataPath in metadataFiles)
            {
                try
                {
                    var metadataJson = await File.ReadAllTextAsync(metadataPath, cancellationToken);
                    var metadata = System.Text.Json.JsonSerializer.Deserialize(metadataJson, TemporaryFileMetadataJsonContext.Default.TemporaryFileMetadata);

                    if (metadata?.ExpiresAt < now)
                    {
                        var fileId = Path.GetFileNameWithoutExtension(metadataPath);
                        await DeleteFileAndMetadataAsync(fileId).ConfigureAwait(false);
                        cleanedCount++;
                        continue;
                    }

                    liveFiles.Add(new StoredTemporaryFile(metadata?.QuotaOwner, metadata?.OriginalSize ?? 0));
                }
                // Intentional: this is a background cleanup pass over one metadata file among
                // many; a single corrupt/unreadable file must not abort the sweep of the rest.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    liveFiles.Add(new StoredTemporaryFile(Owner: null, Bytes: 0));
                    LogProcessMetadataFailed(_logger, metadataPath, ex);
                }
            }

            foreach (var dataPath in dataFiles)
            {
                try
                {
                    var fileId = Path.GetFileNameWithoutExtension(dataPath);
                    // Safe Path.Combine: fileId comes from Path.GetFileNameWithoutExtension,
                    // which strips any directory component, so it can never be rooted.
                    var metadataPath = Path.Join(_options.StorageDirectory, $"{fileId}.meta");
                    if (File.Exists(metadataPath))
                    {
                        continue;
                    }

                    var age = now - File.GetLastWriteTimeUtc(dataPath);
                    if (age < OrphanDataFileSweepAge)
                    {
                        liveFiles.Add(new StoredTemporaryFile(Owner: null, new FileInfo(dataPath).Length));
                        continue;
                    }

                    File.Delete(dataPath);
                    cleanedCount++;
                }
                // Intentional: same rationale as the metadata-file loop above — one orphaned
                // data file failing must not abort the rest of the sweep.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogProcessMetadataFailed(_logger, dataPath, ex);
                }
            }

            if (cleanedCount > 0)
            {
                LogExpiredFilesCleanedUp(_logger, cleanedCount);
            }
        }
        // Intentional: this cleanup pass runs on a background timer/service; a directory
        // enumeration failure must not crash the caller — log and let the next scheduled
        // pass retry.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCleanupFailed(_logger, ex);
        }

        return liveFiles;
    }

    private Task DeleteFileAndMetadataAsync(string fileId)
    {
        // Defense-in-depth: fileId always originates from a generated Guid or an
        // already-validated identifier at call sites, but this method has no callers
        // outside this class — guard here too so Path.Combine below can never be
        // handed a rooted/absolute segment that would silently discard StorageDirectory.
        if (!IsSafeFileId(fileId))
        {
            return Task.CompletedTask;
        }

        try
        {
            // Delete metadata file
            var metadataPath = Path.Join(_options.StorageDirectory, $"{fileId}.meta");
            if (File.Exists(metadataPath))
            {
                File.Delete(metadataPath);
            }

            // Delete data file (try different extensions)
            var possibleExtensions = _allowedExtensions;
            foreach (var ext in possibleExtensions)
            {
                var filePath = Path.Join(_options.StorageDirectory, $"{fileId}{ext}");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    break;
                }
            }
        }
        // Intentional: this is a best-effort delete (called from cleanup sweeps and
        // failure-path rollback in StoreTemporaryFileAsync); an I/O failure must not
        // propagate, since the caller has no recovery action beyond logging.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDeleteFileFailed(_logger, fileId, ex);
        }

        return Task.CompletedTask;
    }

    private static bool IsSafeFileId(string fileId)
    {
        return !string.IsNullOrEmpty(fileId)
            && fileId.IndexOfAny(['/', '\\']) < 0
            && !Path.IsPathRooted(fileId);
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
            _ => ""
        };
    }

    private static async Task WriteOwnerOnlyAsync(string path, byte[] data, CancellationToken cancellationToken)
    {
        // Exclusive, owner-only creation: the name is a fresh GUID, so an existing file or link
        // at this path is never followed or overwritten.
        await using var stream = PrivateTempFile.Create(path, FileOptions.Asynchronous, bufferSize: 4096);
        await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        // Shared write gates are process-wide and intentionally live for the process lifetime.
    }

    [LoggerMessage(EventId = 4500, Level = LogLevel.Information,
        Message = "Stored temporary file {FileId} ({Size} bytes, expires {ExpiresAt})")]
    private static partial void LogTemporaryFileStored(ILogger logger, string fileId, int size, DateTimeOffset expiresAt);

    [LoggerMessage(EventId = 4501, Level = LogLevel.Information,
        Message = "Cleaned up {CleanedCount} expired temporary files")]
    private static partial void LogExpiredFilesCleanedUp(ILogger logger, int cleanedCount);

    [LoggerMessage(EventId = 4502, Level = LogLevel.Error,
        Message = "Failed to store temporary file {FileId}")]
    private static partial void LogStoreFileFailed(ILogger logger, string fileId, Exception exception);

    [LoggerMessage(EventId = 4503, Level = LogLevel.Error,
        Message = "Failed to retrieve temporary file {FileId}")]
    private static partial void LogRetrieveFileFailed(ILogger logger, string fileId, Exception exception);

    [LoggerMessage(EventId = 4504, Level = LogLevel.Warning,
        Message = "Failed to process metadata file {MetadataPath}")]
    private static partial void LogProcessMetadataFailed(ILogger logger, string metadataPath, Exception exception);

    [LoggerMessage(EventId = 4505, Level = LogLevel.Error,
        Message = "Failed to cleanup expired temporary files")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4506, Level = LogLevel.Warning,
        Message = "Failed to delete temporary file {FileId}")]
    private static partial void LogDeleteFileFailed(ILogger logger, string fileId, Exception exception);

    [LoggerMessage(EventId = 4507, Level = LogLevel.Warning,
        Message = "Temporary file storage refused a write: {Reason}")]
    private static partial void LogTemporaryStorageRefused(ILogger logger, string reason);

    [JsonSerializable(typeof(TemporaryFileMetadata))]
    private sealed partial class TemporaryFileMetadataJsonContext : JsonSerializerContext
    {
    }

    private sealed class TemporaryFileMetadata
    {
        public string? ContentType { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public long OriginalSize { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? AuthorizedPrincipalKey { get; set; }
        public string? QuotaOwner { get; set; }
    }
}

// Shared canonical ownership key for local and cloud-backed temporary files. Authenticated callers
// are bound by authentication scheme, issuer, tenant, and unique key/subject identifier, and fail
// closed when no unique identifier can be resolved rather than falling back to anonymous access.
internal static class TemporaryFilePrincipalKey
{
    public static string? ResolveForStorage(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return TryResolveAuthenticatedKey(principal)
            ?? throw new InvalidOperationException(
                "Authenticated principal does not carry a unique identity for temporary file ownership.");
    }

    public static string? ResolveForRead(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return TryResolveAuthenticatedKey(principal);
    }

    public static bool IsAuthorized(string? authorizedPrincipalKey, ClaimsPrincipal? principal)
    {
        if (string.IsNullOrWhiteSpace(authorizedPrincipalKey))
        {
            return true;
        }

        var principalKey = ResolveForRead(principal);
        return principalKey is not null
            && string.Equals(principalKey, authorizedPrincipalKey, StringComparison.Ordinal);
    }

    public static bool IsOwner(string? authorizedPrincipalKey, ClaimsPrincipal principal)
        => !string.IsNullOrWhiteSpace(authorizedPrincipalKey) && IsAuthorized(authorizedPrincipalKey, principal);

    private static string? TryResolveAuthenticatedKey(ClaimsPrincipal principal)
        => OwnerIdentityScope.TryResolvePrincipalBindingKey(principal);
}
