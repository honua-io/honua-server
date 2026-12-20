// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Options;

namespace Honua.FileStorage;

// Replicas that share the storage volume can write, assemble and read the same session.
internal sealed partial class LocalStagedContentStore(
    IOptions<LocalStorageOptions> options, ILogger<LocalStagedContentStore> logger) : IStagedContentStore
{
    private const int CopyBufferBytes = 80 * 1024;
    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _root = Path.GetFullPath(Path.Join(options.Value.ResolveBasePath(), "staged-uploads"));

    public async Task<StagedContentWrite> WritePartAsync(
        Guid sessionId, StagedPartContent part, CancellationToken cancellationToken = default)
    {
        var storageKey = string.Create(CultureInfo.InvariantCulture, $"part-{part.PartNumber}.{Guid.NewGuid():N}");
        using var content = new StagedContentDigestStream(part.Content, part.SizeBytes);
        return await WriteAsync(sessionId, storageKey, content, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StagedContentWrite> AssembleAsync(
        Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default)
    {
        await using var joined = new StagedPartSequenceStream(
            parts, (part, _) => Task.FromResult<Stream>(OpenPart(sessionId, part.StorageKey)));
        using var content = new StagedContentDigestStream(joined, parts.Sum(part => part.SizeBytes));
        return await WriteAsync(sessionId, $"content.{Guid.NewGuid():N}", content, cancellationToken).ConfigureAwait(false);
    }

    public Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => GuardAsync<Stream>(sessionId, () => Task.FromResult<Stream>(OpenForRead(sessionId, storageKey)));

    public Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, () =>
        {
            if (Directory.Exists(SessionDirectory(sessionId)))
            {
                File.Delete(ContentPath(sessionId, storageKey));
            }

            return Task.FromResult(true);
        });

    public Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, () =>
        {
            var directory = new DirectoryInfo(SessionDirectory(sessionId));
            if (!directory.Exists)
            {
                return Task.FromResult(true);
            }

            foreach (var file in directory.EnumerateFiles().Where(file => file.Name != retainedStorageKey))
            {
                cancellationToken.ThrowIfCancellationRequested();
                file.Delete();
            }

            return Task.FromResult(true);
        });

    public Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, () =>
        {
            var directory = SessionDirectory(sessionId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            return Task.FromResult(true);
        });

    private Task<StagedContentWrite> WriteAsync(
        Guid sessionId, string storageKey, StagedContentDigestStream content, CancellationToken cancellationToken)
        => GuardAsync(sessionId, async () =>
        {
            CreateSessionDirectory(sessionId);
            var path = ContentPath(sessionId, storageKey);
            try
            {
                await using var file = CreateFile(path);
                await content.CopyToAsync(file, CopyBufferBytes, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(file.SafeFileHandle);
                return new StagedContentWrite(storageKey, content.BytesRead, content.Digest());
            }
            catch
            {
                DeleteUnfinished(sessionId, path);
                throw;
            }
        });

    // The original failure matters more than this one, and the session's cleanup removes whatever stays behind.
    private void DeleteUnfinished(Guid sessionId, string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StorageFailed(logger, sessionId, exception.GetType().Name);
        }
    }

    // Provider messages carry local paths, so only the exception type is logged and nothing reaches the caller.
    private async Task<T> GuardAsync<T>(Guid sessionId, Func<Task<T>> access)
    {
        try
        {
            return await access().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && !IsClientDisconnect(exception))
        {
            StorageFailed(logger, sessionId, exception.GetType().Name);
            throw StagedUploadException.StorageUnavailable();
        }
    }

    private static bool IsClientDisconnect(Exception exception)
        => exception is BadHttpRequestException or ConnectionResetException;

    private void CreateSessionDirectory(Guid sessionId)
    {
        var directory = SessionDirectory(sessionId);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, OwnerOnlyDirectory);
        }
    }

    private static FileStream CreateFile(string path)
    {
        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            BufferSize = 0,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = OwnerOnlyFile;
        }

        return new FileStream(path, fileOptions);
    }

    private FileStream OpenForRead(Guid sessionId, string storageKey)
        => new(ContentPath(sessionId, storageKey), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });

    private FileStream OpenPart(Guid sessionId, string storageKey)
    {
        try
        {
            return OpenForRead(sessionId, storageKey);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            StorageFailed(logger, sessionId, exception.GetType().Name);
            throw StagedUploadException.PartLost();
        }
    }

    private string SessionDirectory(Guid sessionId) => Path.Join(_root, sessionId.ToString("N"));

    private string ContentPath(Guid sessionId, string storageKey)
        => storageKey.Length > 0 && Path.GetFileName(storageKey) == storageKey && storageKey is not ("." or "..")
            ? Path.Join(SessionDirectory(sessionId), storageKey)
            : throw new ArgumentException("The storage key is not a staged content name.", nameof(storageKey));

    [LoggerMessage(EventId = 5650, Level = LogLevel.Warning,
        Message = "Staged upload storage failed for session {SessionId}: {FailureType}.")]
    private static partial void StorageFailed(ILogger logger, Guid sessionId, string failureType);
}
