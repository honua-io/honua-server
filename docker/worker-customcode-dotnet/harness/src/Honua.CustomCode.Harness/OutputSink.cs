// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.CustomCode.Sdk;

namespace Honua.CustomCode.Harness;

/// <summary>Raised when staged artifacts exceed the job's output-size cap.</summary>
public sealed class OutputSizeExceededException(string message) : Exception(message);

/// <summary>
/// Collects artifacts a tool wants persisted to the job's output prefix and enforces
/// the per-job output-size cap eagerly. The harness uploads after the tool returns.
/// Mirrors the Python harness's <c>OutputSink</c>.
/// </summary>
public sealed class OutputSink : IOutputSink
{
    private readonly long _maxTotalBytes;
    private readonly string? _workDirectory;
    private readonly List<Artifact> _artifacts = [];
    private long _totalBytes;

    /// <summary>Creates a sink with a positive total-size cap.</summary>
    /// <param name="maxTotalBytes">The maximum total bytes across all artifacts.</param>
    public OutputSink(long maxTotalBytes)
        : this(maxTotalBytes, workDirectory: null)
    {
    }

    internal OutputSink(long maxTotalBytes, string? workDirectory)
    {
        if (maxTotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), "maxTotalBytes must be positive.");
        }

        _maxTotalBytes = maxTotalBytes;
        _workDirectory = string.IsNullOrWhiteSpace(workDirectory)
            ? null
            : Path.GetFullPath(workDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>The registered artifacts, in registration order.</summary>
    public IReadOnlyList<Artifact> Artifacts => _artifacts;

    /// <summary>The total staged bytes so far.</summary>
    public long TotalBytes => _totalBytes;

    /// <inheritdoc />
    public Artifact AddArtifact(string name, string path)
    {
        ValidateArtifactName(name);
        if (_artifacts.Any(artifact => string.Equals(artifact.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Artifact name '{name}' is already registered.", nameof(name));
        }

        var (resolved, size) = ValidateArtifactPath(path, _workDirectory);
        var projected = ProjectTotalBytes(name, size);
        var artifact = new Artifact(name, resolved, size);
        _artifacts.Add(artifact);
        _totalBytes = projected;
        return artifact;
    }

    internal static void ValidateTransportArtifactName(string name)
    {
        if (string.IsNullOrEmpty(name)
            || !Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)
            || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Artifact name '{name}' must be a simple file name.", nameof(name));
        }
    }

    internal static void ValidateArtifactName(string name)
    {
        ValidateTransportArtifactName(name);
        if (string.Equals(name, EventJournal.FileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Artifact name '{name}' is reserved for the harness event journal.", nameof(name));
        }
    }

    internal static (string ResolvedPath, long SizeBytes) ValidateArtifactPath(string path, string? workDirectory)
    {
        var resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved))
        {
            throw new FileNotFoundException($"Artifact path does not exist: {resolved}");
        }

        if (LaunchSandbox.IsReparsePoint(resolved))
        {
            throw new IOException("Output artifacts cannot be or traverse symbolic links.");
        }

        if (!string.IsNullOrWhiteSpace(workDirectory))
        {
            ValidateWorkDirectoryContainment(resolved, workDirectory);
        }

        var info = new FileInfo(resolved);
        return (resolved, info.Length);
    }

    internal static void ValidateStagedArtifacts(IEnumerable<Artifact> artifacts, string? workDirectory)
    {
        foreach (var artifact in artifacts)
        {
            ValidateArtifactName(artifact.Name);
            var (_, actualSize) = ValidateArtifactPath(artifact.Path, workDirectory);
            if (actualSize != artifact.SizeBytes)
            {
                throw new IOException($"Artifact '{artifact.Name}' changed size after registration.");
            }
        }
    }

    private static void ValidateWorkDirectoryContainment(string resolvedPath, string workDirectory)
    {
        var fullWork = Path.GetFullPath(workDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(fullWork, resolvedPath);
        if (Path.IsPathRooted(relative)
            || relative == "."
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException("Output artifacts must be files inside the work directory.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var candidate = resolvedPath;
        while (!string.Equals(candidate, fullWork, comparison))
        {
            if (LaunchSandbox.IsReparsePoint(candidate))
            {
                throw new IOException("Output artifacts cannot be or traverse symbolic links.");
            }

            candidate = Path.GetDirectoryName(candidate)
                ?? throw new IOException("Output artifact ancestry does not reach the work directory.");
        }
    }

    private long ProjectTotalBytes(string name, long size)
    {
        try
        {
            return ProjectCheckedTotal(_totalBytes, size, _maxTotalBytes);
        }
        catch (OutputSizeExceededException ex)
        {
            throw new OutputSizeExceededException($"Adding artifact '{name}' ({size} bytes): {ex.Message}");
        }
    }

    internal static long ProjectCheckedTotal(long currentBytes, long size, long maxTotalBytes)
    {
        long projected;
        try
        {
            projected = checked(currentBytes + size);
        }
        catch (OverflowException)
        {
            throw new OutputSizeExceededException(
                $"would overflow and exceed the output cap of {maxTotalBytes} bytes.");
        }

        if (projected > maxTotalBytes)
        {
            throw new OutputSizeExceededException(
                $"would exceed the output cap of {maxTotalBytes} bytes (already staged {currentBytes} bytes).");
        }

        return projected;
    }
}
