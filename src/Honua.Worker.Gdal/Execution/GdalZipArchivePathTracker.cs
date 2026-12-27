// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;

namespace Honua.Worker.Gdal.Execution;

internal sealed class GdalZipArchivePathTracker
{
    internal const string ConflictingPathsMessage = "Archive contains conflicting entry paths.";

    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);

    public bool TryRegister(ZipArchiveEntry entry)
    {
        var normalized = entry.FullName.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0 || !RegisterAncestors(normalized))
        {
            return false;
        }

        if (IsDirectoryEntry(entry))
        {
            if (_files.Contains(normalized))
            {
                return false;
            }

            _directories.Add(normalized);
            return true;
        }

        return !_directories.Contains(normalized) && _files.Add(normalized);
    }

    private bool RegisterAncestors(string normalized)
    {
        var separator = normalized.IndexOf('/');
        while (separator >= 0)
        {
            var ancestor = normalized[..separator];
            if (_files.Contains(ancestor))
            {
                return false;
            }

            _directories.Add(ancestor);
            separator = normalized.IndexOf('/', separator + 1);
        }

        return true;
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry)
        => string.IsNullOrEmpty(entry.Name)
            || entry.FullName.EndsWith('/')
            || entry.FullName.EndsWith('\\');
}
