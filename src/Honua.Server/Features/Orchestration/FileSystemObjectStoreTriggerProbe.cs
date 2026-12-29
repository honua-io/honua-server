// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;

namespace Honua.Server.Features.Orchestration;

internal sealed class FileSystemObjectStoreTriggerProbe : IObjectStoreTriggerProbe
{
    private readonly Dictionary<string, string> _roots;

    public FileSystemObjectStoreTriggerProbe(IReadOnlyDictionary<string, string> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _roots = new Dictionary<string, string>(roots, StringComparer.Ordinal);
    }

    public Task<ObjectStoreProbeResult?> ProbeNewestAsync(
        ObjectStoreTriggerConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_roots.TryGetValue(config.StoreId, out var root) || string.IsNullOrWhiteSpace(root))
        {
            return Task.FromResult<ObjectStoreProbeResult?>(null);
        }

        var searchRoot = ResolveContainedSearchRoot(root, config.Prefix);
        if (searchRoot is null || !Directory.Exists(searchRoot))
        {
            return Task.FromResult<ObjectStoreProbeResult?>(null);
        }

        return Task.FromResult(FindNewestFile(root, searchRoot, cancellationToken));
    }

    private static string? ResolveContainedSearchRoot(string root, string? prefix)
    {
        var canonicalRoot = ResolveCanonicalDirectoryPath(root);
        if (canonicalRoot is null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(prefix))
        {
            return canonicalRoot;
        }

        if (Path.IsPathRooted(prefix))
        {
            return null;
        }

        var combined = Path.GetFullPath(Path.Join(canonicalRoot, prefix));
        if (!IsWithinRoot(combined, canonicalRoot))
        {
            return null;
        }

        var canonicalCombined = ResolveCanonicalDirectoryPath(combined);
        if (canonicalCombined is null || !IsWithinRoot(canonicalCombined, canonicalRoot))
        {
            return null;
        }

        return canonicalCombined;
    }

    private static bool IsWithinRoot(string candidatePath, string normalizedRoot)
    {
        var rootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return string.Equals(candidatePath, normalizedRoot, StringComparison.Ordinal)
            || candidatePath.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    private static string? ResolveCanonicalDirectoryPath(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var info = new DirectoryInfo(fullPath);
            if (!info.Exists)
            {
                return null;
            }

            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            return Path.GetFullPath(resolved?.FullName ?? info.FullName);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ObjectStoreProbeResult? FindNewestFile(
        string root,
        string searchRoot,
        CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };

        ObjectStoreProbeResult? newest = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(searchRoot, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryReadCandidate(root, path) is { } candidate
                    && (newest is null || string.CompareOrdinal(candidate.Marker, newest.Value.Marker) > 0))
                {
                    newest = candidate;
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return newest;
    }

    private static ObjectStoreProbeResult? TryReadCandidate(string root, string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            return new ObjectStoreProbeResult
            {
                Key = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'),
                LastModified = fileInfo.LastWriteTimeUtc
            };
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
