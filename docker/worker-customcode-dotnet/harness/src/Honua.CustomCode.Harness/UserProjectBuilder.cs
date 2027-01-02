// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.CustomCode.Harness;

/// <summary>Raised when restoring/building the user's project fails.</summary>
public sealed class UserBuildException(string message) : Exception(message);

/// <summary>The result of building a user project.</summary>
/// <param name="ProjectPath">The resolved absolute path of the user's <c>.csproj</c>.</param>
/// <param name="OutputDirectory">The directory holding the built assemblies.</param>
public sealed record UserBuildResult(string ProjectPath, string OutputDirectory);

internal sealed record UserBuildTarget(string SourceRoot, string DepsManifest, string OutputDirectory);

/// <summary>
/// Restores + builds the user's <c>.csproj</c> against the warm NuGet cache baked into
/// the image (NetTopologySuite + the Honua .NET SDK), so the common tool needs no
/// network restore. This is the .NET analogue of the Python harness's
/// <c>deps.py</c> (which <c>pip install -r requirements.txt</c>) — for .NET the
/// "deps manifest" IS the user project, and the runtime compile produces the assembly
/// the entrypoint loader activates.
/// </summary>
public sealed class UserProjectBuilder
{
    internal static readonly TimeSpan DefaultBuildTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<IReadOnlyList<string>, string?, CancellationToken, ProcessResult> _runner;
    private readonly TimeSpan _buildTimeout;

    // The image's warm NuGet package folder, the user build's only package source.
    internal static string WarmPackageSource { get; } =
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured ? configured : "/opt/nuget/packages";

    internal static string OfflineNuGetConfigPath { get; } =
        Path.Join(Path.GetDirectoryName(WarmPackageSource) ?? "/opt/nuget", "NuGet.config");

    /// <summary>Creates a project builder.</summary>
    /// <param name="dotnetRunner">An injectable <c>dotnet</c> runner (for tests); defaults to invoking the real SDK.</param>
    public UserProjectBuilder(Func<IReadOnlyList<string>, string?, ProcessResult>? dotnetRunner = null)
        : this(dotnetRunner, DefaultBuildTimeout)
    {
    }

    internal UserProjectBuilder(
        Func<IReadOnlyList<string>, string?, ProcessResult>? dotnetRunner,
        TimeSpan buildTimeout)
    {
        if (buildTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(buildTimeout), "buildTimeout must be positive.");
        }

        _buildTimeout = buildTimeout;
        _runner = dotnetRunner is not null
            ? (args, cwd, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return dotnetRunner(args, cwd);
            }
            : (args, cwd, ct) => RunDotnet(args, cwd, ct);
    }

    /// <summary>
    /// Resolve <paramref name="depsManifest"/> relative to <paramref name="sourceRoot"/>
    /// (no <c>..</c> escapes), then <c>dotnet build -c Release</c> it into
    /// <paramref name="outputDirectory"/>. Returns the built output directory.
    /// </summary>
    /// <param name="sourceRoot">The cloned source root.</param>
    /// <param name="depsManifest">The repo-relative path to the user's <c>.csproj</c>.</param>
    /// <param name="outputDirectory">The directory to emit the build into.</param>
    /// <returns>The resolved project path + the build output directory.</returns>
    /// <exception cref="UserBuildException">On a path-escape, a missing project, or a failed build.</exception>
    public UserBuildResult Build(string sourceRoot, string depsManifest, string outputDirectory)
        => Build(new UserBuildTarget(sourceRoot, depsManifest, outputDirectory));

    internal UserBuildResult Build(UserBuildTarget target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (root, project) = ResolveAndValidateProject(target.SourceRoot, target.DepsManifest);
        Directory.CreateDirectory(target.OutputDirectory);
        var args = BuildDotnetArguments(project, target.OutputDirectory);
        var result = _runner(args, root, cancellationToken);
        if (result.ExitCode != 0)
        {
            var tail = (result.StdErr + "\n" + result.StdOut).Trim();
            if (tail.Length > 4000)
            {
                tail = tail[^4000..];
            }

            throw new UserBuildException($"dotnet build {project} failed ({result.ExitCode}): {tail}");
        }

        return new UserBuildResult(project, target.OutputDirectory);
    }

    private static (string Root, string Project) ResolveAndValidateProject(string sourceRoot, string depsManifest)
    {
        if (Path.IsPathRooted(depsManifest))
        {
            throw new UserBuildException($"deps_manifest '{depsManifest}' must be relative to the source root.");
        }

        var root = Path.GetFullPath(sourceRoot);
        var project = Path.GetFullPath(Path.Join(root, depsManifest));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!project.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new UserBuildException($"deps_manifest '{depsManifest}' escapes the source root.");
        }

        if (!File.Exists(project))
        {
            throw new UserBuildException($"deps_manifest project not found: {project}");
        }

        RejectSymlinkTraversal(root, project, depsManifest);
        return (root, project);
    }

    private static void RejectSymlinkTraversal(string root, string project, string depsManifest)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var candidate = project;
        while (!string.Equals(candidate, root, comparison))
        {
            if (LaunchSandbox.IsReparsePoint(candidate))
            {
                throw new UserBuildException($"deps_manifest '{depsManifest}' cannot be or traverse a symbolic link.");
            }

            candidate = Path.GetDirectoryName(candidate)
                ?? throw new UserBuildException($"deps_manifest '{depsManifest}' escapes the source root.");
        }
    }

    private static List<string> BuildDotnetArguments(string project, string outputDirectory)
    {
        var args = new List<string>
        {
            "build",
            project,
            "--configuration", "Release",
            "--nologo",
            "--disable-build-servers",
            "--source", WarmPackageSource,
            "-p:RestoreIgnoreFailedSources=false",
            "-p:RestoreAdditionalProjectSources=",
            "-p:RestoreAdditionalProjectFallbackFolders=",
            "--output", outputDirectory,
            "-p:TreatWarningsAsErrors=false",
            "-p:NuGetAudit=false",
        };
        if (File.Exists(OfflineNuGetConfigPath))
        {
            args.Add($"-p:RestoreConfigFile={OfflineNuGetConfigPath}");
        }

        return args;
    }

    private ProcessResult RunDotnet(
        IReadOnlyList<string> args,
        string? cwd,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = cwd ?? string.Empty,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        RemoveCredentials(psi);
        EnsureWritableCliHome(psi, cwd);
        using var process = Process.Start(psi)
            ?? throw new UserBuildException("failed to start dotnet.");
        return DrainAndWaitForBuild(process, _buildTimeout, cancellationToken);
    }

    internal static ProcessResult DrainAndWaitForBuild(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return SourceFetch.DrainAndWaitProcess(process, timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new UserBuildException($"dotnet build timed out after {timeout.TotalSeconds:0.#}s.");
        }
    }

    // The build runs the user's MSBuild targets before the harness scrubs its own environment,
    // so the dotnet process starts without the job credentials.
    internal static void RemoveCredentials(ProcessStartInfo psi)
    {
        foreach (var name in CredentialSandbox.StrippedEnvVars)
        {
            psi.Environment.Remove(name);
        }
    }

    internal static void EnsureWritableCliHome(ProcessStartInfo psi, string? fallbackDirectory)
    {
        var fallback = !string.IsNullOrWhiteSpace(fallbackDirectory) && Directory.Exists(fallbackDirectory)
            ? fallbackDirectory
            : Path.GetTempPath();

        EnsureDirectoryEnv(psi, "HOME", fallback);
        EnsureDirectoryEnv(psi, "DOTNET_CLI_HOME", psi.Environment["HOME"]!);
    }

    private static void EnsureDirectoryEnv(ProcessStartInfo psi, string name, string fallback)
    {
        if (psi.Environment.TryGetValue(name, out var existing)
            && !string.IsNullOrWhiteSpace(existing)
            && Directory.Exists(existing))
        {
            return;
        }

        psi.Environment[name] = fallback;
    }
}
