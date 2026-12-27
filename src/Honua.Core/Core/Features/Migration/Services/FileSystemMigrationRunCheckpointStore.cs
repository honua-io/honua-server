// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.Migration.Services;

// A checkpoint written here cannot resume on another node; production must use the shared store.
public sealed class FileSystemMigrationRunCheckpointStore : IMigrationRunCheckpointStore, IDisposable
{
    internal const int MaxRunIdLength = 256;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _rootDirectory;

    public FileSystemMigrationRunCheckpointStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = rootDirectory;
        Directory.CreateDirectory(_rootDirectory);
    }

    public string RootDirectory => _rootDirectory;

    public async ValueTask SaveAsync(MigrationRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.RunId.Length > MaxRunIdLength)
        {
            throw new ArgumentException(
                $"Run identifier exceeds maximum length of {MaxRunIdLength} characters.",
                nameof(checkpoint));
        }

        var sanitized = MigrationRunCheckpointSanitizer.Sanitize(checkpoint);
        var path = PathFor(sanitized.RunId);
        var segment = SafePathSegment(sanitized.RunId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(
                sanitized,
                MigrationRunCheckpointJsonContext.Default.MigrationRunCheckpoint);
            var tempPath = Path.Join(_rootDirectory, $".{segment}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<MigrationRunCheckpoint?> LoadAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var path = PathFor(runId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            string json;
            try
            {
                json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }

            var checkpoint = JsonSerializer.Deserialize(
                json,
                MigrationRunCheckpointJsonContext.Default.MigrationRunCheckpoint);
            return checkpoint is null ? null : MigrationRunCheckpointSanitizer.Sanitize(checkpoint);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<bool> DeleteAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var path = PathFor(runId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private string PathFor(string runId)
    {
        var segment = SafePathSegment(runId);
        var candidate = Path.GetFullPath(Path.Join(_rootDirectory, $"{segment}.json"));
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_rootDirectory));
        var root = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Path traversal detected: the resolved path escapes the checkpoint root directory.");
        }

        return candidate;
    }

    private static string SafePathSegment(string runId)
    {
        if (runId.Length > MaxRunIdLength)
        {
            throw new ArgumentException(
                $"Run identifier exceeds maximum length of {MaxRunIdLength} characters.",
                nameof(runId));
        }

        // SHA-256 hex encoding is injective across path separators and special characters
        // while staying well under OS file-name length limits.
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId)));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup for a failed temp-file write.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup for a failed temp-file write.
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(MigrationRunCheckpoint))]
public sealed partial class MigrationRunCheckpointJsonContext : JsonSerializerContext
{
}
