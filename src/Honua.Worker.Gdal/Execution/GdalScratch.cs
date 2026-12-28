// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalScratch
{
    private static readonly AsyncLocal<AttemptScope?> CurrentAttempt = new();

    private sealed record AttemptScope(string OperationId, string Subdirectory);

    private sealed class ScopeRestore(AttemptScope? previous) : IDisposable
    {
        public void Dispose() => CurrentAttempt.Value = previous;
    }

    public static IDisposable BeginAttempt(string operationId, int attemptCount)
    {
        ValidateOperationId(operationId);
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var subdirectory = $"attempt-{Math.Max(attemptCount, 0)}-{suffix}";
        var previous = CurrentAttempt.Value;
        CurrentAttempt.Value = new AttemptScope(operationId, subdirectory);
        return new ScopeRestore(previous);
    }

    public static string CreateWorkspace(string scratchRoot, string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);
        ValidateOperationId(operationId);

        var root = Path.GetFullPath(scratchRoot);
        // operationId is attacker-influenced (a job operation id) but is validated
        // above to contain no path-separator characters and not be rooted, so it can
        // never make Path.Join here silently discard root; the containment check
        // below is the actual escape guard.
        var workspace = CurrentAttempt.Value is { } attempt
            && string.Equals(attempt.OperationId, operationId, StringComparison.Ordinal)
                ? Path.GetFullPath(Path.Join(root, operationId, attempt.Subdirectory))
                : Path.GetFullPath(Path.Join(root, operationId));
        var rootPrefix = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!workspace.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("GDAL scratch workspace must remain under the configured scratch root.");
        }

        Directory.CreateDirectory(workspace);
        return workspace;
    }

    public static void TryCleanup<T>(string workspace, ILogger<T> logger)
    {
        try
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
        catch (IOException ex)
        {
            Log.CleanupFailed(logger, workspace, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.CleanupFailed(logger, workspace, ex.Message);
        }

        TryRemoveEmptyAttemptParent(workspace);
    }

    private static void ValidateOperationId(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        if (operationId is "." or ".." ||
            operationId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            operationId.Contains(Path.DirectorySeparatorChar) ||
            operationId.Contains(Path.AltDirectorySeparatorChar) ||
            Path.IsPathRooted(operationId))
        {
            throw new InvalidOperationException("GDAL scratch operation id contains invalid path characters.");
        }
    }

    private static void TryRemoveEmptyAttemptParent(string workspace)
    {
        if (CurrentAttempt.Value is not { } attempt)
        {
            return;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(workspace);
        if (!string.Equals(Path.GetFileName(trimmed), attempt.Subdirectory, StringComparison.Ordinal))
        {
            return;
        }

        var parent = Path.GetDirectoryName(trimmed);
        if (parent is null || !string.Equals(Path.GetFileName(parent), attempt.OperationId, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            Directory.Delete(parent, recursive: false);
        }
        catch (IOException)
        {
            // Another attempt may still hold a sibling directory under the same operation id.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of the empty parent directory.
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9260, LogLevel.Warning,
            "GDAL worker scratch cleanup failed for {Workspace}: {Reason}")]
        public static partial void CleanupFailed(ILogger logger, string workspace, string reason);
    }
}
