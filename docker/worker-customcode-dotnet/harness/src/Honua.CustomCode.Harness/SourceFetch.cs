// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;

namespace Honua.CustomCode.Harness;

/// <summary>Raised when cloning/checkout/verification of user code fails.</summary>
public sealed class SourceFetchException(string message) : Exception(message)
{
    internal bool IsTimeout { get; init; }
}

/// <summary>The outcome of running a process: exit code + captured stdout/stderr.</summary>
/// <param name="ExitCode">The process exit code.</param>
/// <param name="StdOut">Captured standard output.</param>
/// <param name="StdErr">Captured standard error.</param>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

internal sealed record PinnedSourceTarget(string RepoUrl, string GitRef, string Destination);

/// <summary>
/// Clone + pin user code at an exact git SHA, then verify the checkout. The harness
/// only ever runs code at a fully-pinned 40-hex SHA; after fetching we
/// <c>git rev-parse HEAD</c> and assert it equals the requested SHA. Mirrors the
/// Python harness's <c>sourcefetch.py</c>.
/// </summary>
public sealed class SourceFetch
{
    private const int KillWaitTimeoutMs = 5000;

    internal static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<IReadOnlyList<string>, string?, CancellationToken, ProcessResult> _runner;
    private readonly TimeSpan _gitTimeout;

    /// <summary>Creates a source fetcher.</summary>
    /// <param name="gitRunner">An injectable git runner (for tests); defaults to invoking the real git binary.</param>
    public SourceFetch(Func<IReadOnlyList<string>, string?, ProcessResult>? gitRunner = null)
        : this(gitRunner, DefaultGitTimeout)
    {
    }

    internal SourceFetch(
        Func<IReadOnlyList<string>, string?, ProcessResult>? gitRunner,
        TimeSpan gitTimeout)
    {
        if (gitTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gitTimeout), "gitTimeout must be positive.");
        }

        _gitTimeout = gitTimeout;
        _runner = gitRunner is not null
            ? (args, cwd, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return gitRunner(args, cwd);
            }
            : (args, cwd, ct) => RunGit(args, cwd, ct);
    }

    /// <summary>
    /// Clone <paramref name="repoUrl"/> and check out exactly <paramref name="gitRef"/>
    /// (a 40-hex SHA), then assert <c>rev-parse HEAD == sha</c>.
    /// </summary>
    /// <param name="repoUrl">The git repository URL.</param>
    /// <param name="gitRef">The pinned 40-hex commit SHA.</param>
    /// <param name="destination">The destination directory.</param>
    /// <returns>The destination directory.</returns>
    /// <exception cref="SourceFetchException">On any clone/checkout/verify failure.</exception>
    public string ClonePinned(string repoUrl, string gitRef, string destination)
        => ClonePinned(new PinnedSourceTarget(repoUrl, gitRef, destination));

    internal string ClonePinned(PinnedSourceTarget target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!JobSpec.IsValidGitSha(target.GitRef))
        {
            throw new SourceFetchException($"refusing to fetch non-SHA git_ref '{target.GitRef}' (must be 40-hex).");
        }

        Directory.CreateDirectory(target.Destination);
        Git(target.Destination, cancellationToken, "init", "--quiet");
        Git(target.Destination, cancellationToken, "remote", "add", "origin", target.RepoUrl);
        FetchPinnedRef(target.Destination, target.GitRef, cancellationToken);
        Git(target.Destination, cancellationToken, "checkout", "--quiet", "--detach", target.GitRef);

        var head = Git(target.Destination, cancellationToken, "rev-parse", "HEAD").Trim();
        if (!string.Equals(head, target.GitRef, StringComparison.Ordinal))
        {
            throw new SourceFetchException(
                $"checkout verification failed: HEAD is '{head}' but expected '{target.GitRef}'.");
        }

        return target.Destination;
    }

    private void FetchPinnedRef(string destination, string gitRef, CancellationToken cancellationToken)
    {
        try
        {
            Git(destination, cancellationToken, "fetch", "--depth", "1", "origin", gitRef);
        }
        catch (SourceFetchException ex) when (!ex.IsTimeout)
        {
            // Some hosts disable uploadpack.allowReachableSHA1InWant; fall back to a
            // shallow clone of the default branch + a deeper fetch by SHA.
            Git(destination, cancellationToken, "fetch", "--depth", "1", "origin");
            Git(destination, cancellationToken, "fetch", "--depth", "50", "origin");
        }
    }

    private string Git(string cwd, CancellationToken cancellationToken, params string[] args)
    {
        var result = _runner(args, cwd, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new SourceFetchException(
                $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
        }

        return result.StdOut ?? string.Empty;
    }

    private ProcessResult RunGit(
        IReadOnlyList<string> args,
        string? cwd,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo("git")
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

        using var process = Process.Start(psi)
            ?? throw new SourceFetchException("failed to start git.");
        return DrainAndWait(process, _gitTimeout, cancellationToken);
    }

    internal static ProcessResult DrainAndWait(Process process)
        => DrainAndWait(process, DefaultGitTimeout);

    internal static ProcessResult DrainAndWait(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return DrainAndWaitProcess(process, timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new SourceFetchException($"git timed out after {timeout.TotalSeconds:0.#}s.")
            {
                IsTimeout = true,
            };
        }
    }

    internal static ProcessResult DrainAndWaitProcess(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCancelled(process, cancellationToken);
        var startedAt = Stopwatch.GetTimestamp();
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(drainCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(drainCts.Token);
        using var registration = cancellationToken.Register(
            static state => KillProcessTree((Process)state!),
            process);
        var exited = process.WaitForExit(ToWaitMilliseconds(timeout));
        ThrowIfCancelled(process, cancellationToken);
        if (!exited)
        {
            AbortOnTimeout(process, drainCts, $"Process timed out after {timeout.TotalSeconds:0.#}s.");
        }

        process.WaitForExit();
        var remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
        if (!TryWaitForDrain([stdoutTask, stderrTask], remaining, cancellationToken))
        {
            AbortOnTimeout(process, drainCts, $"Process output drain timed out after {timeout.TotalSeconds:0.#}s.");
        }

        return new ProcessResult(
            process.ExitCode,
            stdoutTask.GetAwaiter().GetResult(),
            stderrTask.GetAwaiter().GetResult());
    }

    private static void ThrowIfCancelled(Process process, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            return;
        }

        KillProcessTree(process);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void AbortOnTimeout(Process process, CancellationTokenSource drainCts, string message)
    {
        drainCts.Cancel();
        KillProcessTree(process);
        throw new TimeoutException(message);
    }

    private static bool TryWaitForDrain(
        Task[] drainTasks,
        TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        try
        {
            return Task.WaitAll(drainTasks, ToDrainMilliseconds(remaining), cancellationToken);
        }
        catch (AggregateException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static int ToWaitMilliseconds(TimeSpan timeout)
        => (int)Math.Min(int.MaxValue, Math.Max(1, timeout.TotalMilliseconds));

    private static int ToDrainMilliseconds(TimeSpan remaining)
        => remaining <= TimeSpan.Zero
            ? 0
            : (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds));

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(KillWaitTimeoutMs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            // Process exited or was disposed concurrently.
        }
    }
}
