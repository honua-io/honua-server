// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Scoped temporary directory under <see cref="System.IO.Path.GetTempPath()"/> that cleans itself up on disposal.
/// </summary>
public sealed class TempDirectory : IDisposable
{
    private readonly string _tempRoot;
    private int _disposed;

    public TempDirectory(string prefix = "honua-test-")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        _tempRoot = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        DirectoryPath = System.IO.Path.Join(_tempRoot, $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirectoryPath);
    }

    public string DirectoryPath { get; }

    public string Combine(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0)
        {
            return DirectoryPath;
        }

        var parts = new string[segments.Length + 1];
        parts[0] = DirectoryPath;
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return System.IO.Path.Join(parts);
    }

    public string CreateSubdirectory(params string[] segments)
    {
        var path = Combine(segments);
        Directory.CreateDirectory(path);
        return path;
    }

    public string WriteAllText(string relativePath, string content, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Combine(relativePath);
        var parent = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(fullPath, content, encoding ?? Encoding.UTF8);
        return fullPath;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Guard against deleting anything outside the OS temp root.
        var fullPath = System.IO.Path.GetFullPath(DirectoryPath);
        var rootWithSeparator = _tempRoot.EndsWith(System.IO.Path.DirectorySeparatorChar)
            ? _tempRoot
            : _tempRoot + System.IO.Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup on test teardown; avoid masking the original test failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup on test teardown; avoid masking the original test failure.
        }
    }
}
