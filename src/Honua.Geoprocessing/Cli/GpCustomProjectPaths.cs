// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing.Cli;

internal static class GpCustomProjectPaths
{
    public static void ValidateRelativeOrRootPath(string relativePath, string fieldName)
        => ValidateRelativeSegments(relativePath, fieldName);

    public static void ValidateStrictlyInsidePath(string relativePath, string fieldName)
    {
        var segments = ValidateRelativeSegments(relativePath, fieldName);
        if (segments.All(static s => string.Equals(s, ".", StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                $"{GpProjectManifest.FileName}: '{fieldName}' must name a path strictly inside the project root.");
        }
    }

    public static string ResolveContainedOrRootPath(string rootDirectory, string relativePath, string fieldName)
    {
        ValidateRelativeOrRootPath(relativePath, fieldName);
        var fullRoot = TrimTrailingSeparators(Path.GetFullPath(rootDirectory));
        var resolved = TrimTrailingSeparators(Path.GetFullPath(Path.Join(fullRoot, relativePath)));
        if (string.Equals(resolved, fullRoot, PathComparison))
        {
            return fullRoot;
        }

        EnsureUnderDirectory(fullRoot, resolved, fieldName);
        EnsurePhysicalUnderOrEqualRoot(fullRoot, resolved, fieldName);
        return resolved;
    }

    public static string ResolveContainedPath(string rootDirectory, string relativePath, string fieldName)
    {
        ValidateStrictlyInsidePath(relativePath, fieldName);
        var fullRoot = TrimTrailingSeparators(Path.GetFullPath(rootDirectory));
        var resolved = TrimTrailingSeparators(Path.GetFullPath(Path.Join(fullRoot, relativePath)));
        EnsureUnderDirectory(fullRoot, resolved, fieldName);
        EnsurePhysicalStrictlyUnderRoot(fullRoot, resolved, fieldName);
        return resolved;
    }

    public static void ValidateBareFileName(string fileName, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || fileName.Contains('/', StringComparison.Ordinal)
            || fileName.Contains('\\', StringComparison.Ordinal)
            || fileName.Contains('\0', StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"{fieldName} must be a bare file name without path separators or traversal.");
        }
    }

    public static string ValidateReceiptPath(string receiptPath, string runsDirectory)
    {
        if (string.IsNullOrWhiteSpace(receiptPath) || receiptPath.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "harness receipt path must be a valid path inside the test runs directory.");
        }

        var fullRuns = TrimTrailingSeparators(Path.GetFullPath(runsDirectory));
        var fullReceipt = Path.GetFullPath(receiptPath);
        if (!fullReceipt.StartsWith(fullRuns + Path.DirectorySeparatorChar, PathComparison))
        {
            throw new InvalidDataException("harness receipt path must stay inside the test runs directory.");
        }

        EnsurePhysicalReceiptDirectory(fullRuns, fullReceipt);
        return fullReceipt;
    }

    public static void EnsurePhysicalUnderDirectory(string rootDirectory, string targetPath, string fieldName)
    {
        var fullRoot = TrimTrailingSeparators(Path.GetFullPath(rootDirectory));
        if (!Directory.Exists(fullRoot))
        {
            return;
        }

        var physicalRoot = TrimTrailingSeparators(ResolvePhysicalDirectory(fullRoot));
        var physicalTarget = ResolveExistingAncestor(Path.GetFullPath(targetPath));
        if (physicalTarget is null)
        {
            return;
        }

        if (!IsSameOrUnderDirectory(physicalRoot, physicalTarget))
        {
            throw new InvalidDataException(
                $"{fieldName} resolves outside the allowed directory via a symbolic link.");
        }
    }

    private static bool IsSameOrUnderDirectory(string rootDirectory, string targetPath)
        => string.Equals(targetPath, rootDirectory, PathComparison)
           || targetPath.StartsWith(rootDirectory + Path.DirectorySeparatorChar, PathComparison);

    public static string ResolvePhysicalDirectory(string directory)
    {
        var remainingLinks = 64;
        return Resolve(directory);

        string Resolve(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var current = Path.GetPathRoot(fullPath)!;
            // Resolve each ancestor: resolving only the leaf misses symlinks such as /var.
            foreach (var segment in fullPath[current.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Join(current, segment);
                var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: false);
                if (target is null)
                {
                    continue;
                }

                if (--remainingLinks < 0)
                {
                    throw new IOException("The authoring directory contains too many symbolic links or a link cycle.");
                }

                // An absolute link target can itself contain aliased ancestors. Restart
                // from its root instead of reintroducing /var after resolving /private/var.
                current = Resolve(target.FullName);
            }

            return current;
        }
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string TrimTrailingSeparators(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string[] ValidateRelativeSegments(string relativePath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"{GpProjectManifest.FileName}: '{fieldName}' must be a non-empty relative path inside the project.");
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException(
                $"{GpProjectManifest.FileName}: '{fieldName}' must be a relative path inside the project.");
        }

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static s => string.Equals(s, "..", StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                $"{GpProjectManifest.FileName}: '{fieldName}' must not contain parent-directory traversal ('..').");
        }

        return segments;
    }

    private static void EnsureUnderDirectory(string fullRoot, string resolved, string fieldName)
    {
        if (!resolved.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison))
        {
            throw new InvalidDataException(
                $"{GpProjectManifest.FileName}: '{fieldName}' resolves outside the project directory.");
        }
    }

    private static void EnsurePhysicalUnderOrEqualRoot(string fullRoot, string resolved, string fieldName)
        => EnsurePhysicalUnderDirectory(fullRoot, resolved, $"{GpProjectManifest.FileName}: '{fieldName}'");

    private static void EnsurePhysicalStrictlyUnderRoot(string fullRoot, string resolved, string fieldName)
    {
        if (!Directory.Exists(fullRoot))
        {
            return;
        }

        var physicalRoot = TrimTrailingSeparators(ResolvePhysicalDirectory(fullRoot));
        var physicalAncestor = ResolveExistingAncestor(resolved);
        if (physicalAncestor is null)
        {
            return;
        }

        if (!physicalAncestor.StartsWith(physicalRoot + Path.DirectorySeparatorChar, PathComparison))
        {
            if (Directory.Exists(resolved) && string.Equals(physicalAncestor, physicalRoot, PathComparison))
            {
                throw new InvalidDataException(
                    $"{GpProjectManifest.FileName}: '{fieldName}' resolves to the project root via a symbolic link.");
            }

            if (!string.Equals(physicalAncestor, physicalRoot, PathComparison))
            {
                throw new InvalidDataException(
                    $"{GpProjectManifest.FileName}: '{fieldName}' resolves outside the project directory via a symbolic link.");
            }
        }
    }

    private static void EnsurePhysicalReceiptDirectory(string fullRuns, string fullReceipt)
    {
        var receiptDir = Path.GetDirectoryName(fullReceipt);
        if (receiptDir is null)
        {
            return;
        }

        EnsurePhysicalUnderDirectory(fullRuns, receiptDir, "harness receipt path");
    }

    private static string? ResolveExistingAncestor(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current)
               && !Directory.Exists(current)
               && !File.Exists(current)
               && !IsSymbolicLink(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
            {
                return null;
            }

            current = parent;
        }

        return string.IsNullOrEmpty(current) ? null : TrimTrailingSeparators(ResolvePhysicalDirectory(current));
    }

    private static bool IsSymbolicLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
