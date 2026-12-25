// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.FileStorage;

// Stored files are not limited in number, so their records stay on disk and none is held in memory.
internal sealed partial class LocalFileMetadataStore(string basePath, ILogger logger)
{
    private const string RecordExtension = ".json";
    private const string RecordPattern = "*" + RecordExtension;
    private const string PendingExtension = ".pending";

    private static readonly EnumerationOptions WholeFolder = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.None,
    };

    // ".metadata" is a compile-time relative literal, so this join can never drop the base path.
    internal string DirectoryPath { get; } = Path.GetFullPath(Path.Join(basePath, ".metadata"));

    internal void Initialize()
    {
        Directory.CreateDirectory(DirectoryPath);
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, RecordPattern).Where(MayUseUnescapedName))
        {
            RenameUnescapedRecord(path);
        }
    }

    internal async Task<CloudFile?> FindAsync(string fileId, CancellationToken cancellationToken)
    {
        if (RecordPath(fileId) is not { } path)
        {
            return null;
        }

        var record = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        return string.Equals(record?.FileId, fileId, StringComparison.Ordinal) ? record : null;
    }

    internal async Task SaveAsync(CloudFile record, CancellationToken cancellationToken)
    {
        var path = RecordPath(record.FileId)
            ?? throw new ArgumentException("The file id cannot be stored.", nameof(record));
        var pending = path + "." + Guid.NewGuid().ToString("N") + PendingExtension;
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(record, FileStorageJsonContext.Default.CloudFile);
            await File.WriteAllBytesAsync(pending, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            TryDelete(pending);
        }
    }

    internal void Delete(string fileId)
    {
        if (RecordPath(fileId) is { } path)
        {
            File.Delete(path);
        }
    }

    internal async IAsyncEnumerable<CloudFile> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, RecordPattern))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryReadAsync(path, cancellationToken).ConfigureAwait(false) is { } record)
            {
                yield return record;
            }
        }
    }

    // Reads only the records of files stored under the folder, whatever else the storage holds.
    internal async IAsyncEnumerable<CloudFile> ReadFolderAsync(
        string folder,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var directory = Path.GetFullPath(Path.Join(basePath, folder));
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        // A file that is replaced during the listing can appear with its old and its new generation.
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*", WholeFolder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var objectKey = ObjectKey(Path.GetRelativePath(basePath, path));
            if (await FindByObjectKeyAsync(objectKey, cancellationToken).ConfigureAwait(false) is { } record && listed.Add(record.FileId))
            {
                yield return record;
            }
        }
    }

    private async Task<CloudFile?> FindByObjectKeyAsync(string objectKey, CancellationToken cancellationToken)
    {
        foreach (var fileId in new[] { objectKey, Path.GetFileNameWithoutExtension(objectKey) })
        {
            if (RecordPath(fileId) is { } path
                && await TryReadAsync(path, cancellationToken).ConfigureAwait(false) is { } record
                && string.Equals(ObjectKey(record.StoragePath), objectKey, StringComparison.Ordinal)
                && File.Exists(Path.Join(basePath, record.StoragePath)))
            {
                return record;
            }
        }

        return null;
    }

    private static string ObjectKey(string storagePath) => GenerationSuffix().Replace(storagePath.Replace('\\', '/'), "$1");

    private async Task<CloudFile?> TryReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        }
        // One unreadable record must not hide the others from a listing or a clean-up pass.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileStorageLog.MetadataLoadFailed(logger, ex, path);
            return null;
        }
    }

    private async Task<CloudFile?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return File.Exists(path)
                ? Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false))
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            FileStorageLog.MetadataLoadFailed(logger, ex, path);
            return null;
        }
    }

    // A record without an ETag gets a stable one, so that clean-up can still delete it conditionally.
    private static CloudFile? Parse(ReadOnlySpan<byte> json)
    {
        var record = JsonSerializer.Deserialize(json, FileStorageJsonContext.Default.CloudFile);
        return record is not null && string.IsNullOrWhiteSpace(record.ETag)
            ? record with { ETag = $"legacy-{record.UploadedAt.UtcDateTime.Ticks:x16}-{record.SizeBytes:x16}" }
            : record;
    }

    // Percent-encodes '%' and the path and drive delimiters, so that distinct ids never share a record.
    private string? RecordPath(string fileId)
    {
        if (fileId.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        var safeName = fileId
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("/", "%2F", StringComparison.Ordinal)
            .Replace("\\", "%5C", StringComparison.Ordinal)
            .Replace(":", "%3A", StringComparison.Ordinal);
        return Path.Join(DirectoryPath, safeName + RecordExtension);
    }

    private static bool MayUseUnescapedName(string path)
    {
        var name = Path.GetFileName(path.AsSpan());
        return name.Contains('_') && !name.Contains('%');
    }

    private void RenameUnescapedRecord(string path)
    {
        try
        {
            if (Parse(File.ReadAllBytes(path)) is not { } record
                || RecordPath(record.FileId) is not { } escapedPath
                || string.Equals(path, escapedPath, StringComparison.Ordinal))
            {
                return;
            }

            if (File.Exists(escapedPath))
            {
                File.Delete(path);
            }
            else
            {
                File.Move(path, escapedPath);
            }
        }
        // One unreadable record must not stop the storage from starting.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FileStorageLog.MetadataLoadFailed(logger, ex, path);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileStorageLog.FileDeleteFailed(logger, ex, path);
        }
    }

    [GeneratedRegex(@"\.honua-[0-9a-f]{32}(\.[^./]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex GenerationSuffix();
}
