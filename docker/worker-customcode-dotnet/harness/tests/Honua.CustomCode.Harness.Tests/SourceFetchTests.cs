// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.CustomCode.Harness;
using Xunit;

namespace Honua.CustomCode.Harness.Tests;

public sealed class SourceFetchTests
{
    private const string ValidSha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void ClonePinned_NonSha_RefusedBeforeGit()
    {
        var called = false;
        var fetch = new SourceFetch((_, _) => { called = true; return new ProcessResult(0, "", ""); });

        var act = () => fetch.ClonePinned("https://github.com/x/y.git", "main", "/tmp/ccnet-x");

        act.Should().Throw<SourceFetchException>().WithMessage("*must be 40-hex*");
        called.Should().BeFalse("git must never be invoked with an unvalidated ref");
    }

    [Fact]
    public void ClonePinned_VerifiesHeadEqualsSha()
    {
        var dir = Directory.CreateTempSubdirectory("ccnet-fetch");
        try
        {
            // Fake git: every command succeeds; rev-parse returns the requested SHA.
            ProcessResult Runner(IReadOnlyList<string> args, string? cwd)
                => args is ["rev-parse", "HEAD"]
                    ? new ProcessResult(0, ValidSha + "\n", "")
                    : new ProcessResult(0, "", "");

            var fetch = new SourceFetch(Runner);
            var result = fetch.ClonePinned("https://github.com/x/y.git", ValidSha, dir.FullName);

            result.Should().Be(dir.FullName);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ClonePinned_HeadMismatch_Throws()
    {
        var dir = Directory.CreateTempSubdirectory("ccnet-fetch");
        try
        {
            ProcessResult Runner(IReadOnlyList<string> args, string? cwd)
                => args is ["rev-parse", "HEAD"]
                    ? new ProcessResult(0, "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef\n", "")
                    : new ProcessResult(0, "", "");

            var fetch = new SourceFetch(Runner);
            var act = () => fetch.ClonePinned("https://github.com/x/y.git", ValidSha, dir.FullName);

            act.Should().Throw<SourceFetchException>().WithMessage("*checkout verification failed*");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ClonePinned_FallsBackWhenDirectShaFetchFails()
    {
        var dir = Directory.CreateTempSubdirectory("ccnet-fetch");
        try
        {
            var fetchedByShaDirectly = false;
            var fellBack = false;

            ProcessResult Runner(IReadOnlyList<string> args, string? cwd)
            {
                if (args.Count >= 5 && args[0] == "fetch" && args[^1] == ValidSha)
                {
                    fetchedByShaDirectly = true;
                    return new ProcessResult(128, "", "server does not allow request for unadvertised object");
                }

                if (args is ["fetch", "--depth", "50", "origin"])
                {
                    fellBack = true;
                }

                return args is ["rev-parse", "HEAD"]
                    ? new ProcessResult(0, ValidSha, "")
                    : new ProcessResult(0, "", "");
            }

            var fetch = new SourceFetch(Runner);
            fetch.ClonePinned("https://github.com/x/y.git", ValidSha, dir.FullName);

            fetchedByShaDirectly.Should().BeTrue();
            fellBack.Should().BeTrue();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void DrainAndWait_LargeConcurrentStdOutAndStdErr_DoesNotDeadlock()
    {
        const int lineCount = 4096;
        using var process = OperatingSystem.IsWindows()
            ? StartRedirectedProcess(
                "powershell",
                "-NoProfile",
                "-Command",
                $"$s = 'x' * 40; for ($i = 0; $i -lt {lineCount}; $i++) {{ [Console]::Out.WriteLine($s); [Console]::Error.WriteLine($s) }}")
            : StartRedirectedProcess(
                "/bin/sh",
                "-c",
                $"i=0; line='xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'; while [ \"$i\" -lt {lineCount} ]; do printf '%s\\n' \"$line\"; printf '%s\\n' \"$line\" >&2; i=$((i+1)); done");
        var result = SourceFetch.DrainAndWait(process);

        result.ExitCode.Should().Be(0);
        result.StdOut.Length.Should().BeGreaterThan(128 * 1024);
        result.StdErr.Length.Should().BeGreaterThan(128 * 1024);
    }

    [Fact]
    public void DrainAndWait_StalledProcess_ThrowsOnTimeoutAndKillsProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartSleepProcess("3");
        var act = () => SourceFetch.DrainAndWait(process, TimeSpan.FromMilliseconds(150));

        act.Should().Throw<SourceFetchException>()
            .WithMessage("*timed out*")
            .Which.IsTimeout.Should().BeTrue();
        process.HasExited.Should().BeTrue();
    }

    [Fact]
    public void ClonePinned_DirectFetchTimeout_DoesNotFallBack()
    {
        var dir = Directory.CreateTempSubdirectory("ccnet-fetch-timeout");
        try
        {
            var fetchCalls = 0;

            ProcessResult Runner(IReadOnlyList<string> args, string? cwd)
            {
                if (args.Count > 0 && args[0] == "fetch")
                {
                    fetchCalls++;
                    throw new SourceFetchException("git timed out after 0.1s.") { IsTimeout = true };
                }

                return new ProcessResult(0, "", "");
            }

            var fetch = new SourceFetch(Runner);
            var act = () => fetch.ClonePinned("https://github.com/x/y.git", ValidSha, dir.FullName);

            act.Should().Throw<SourceFetchException>().WithMessage("*timed out*");
            fetchCalls.Should().Be(1, "a fetch timeout must propagate instead of falling back");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void DrainAndWait_DescendantHoldingPipeOpen_TimesOutWithinBound()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartPipeHoldingDescendantProcess("2");
        var sw = Stopwatch.StartNew();
        var act = () => SourceFetch.DrainAndWait(process, TimeSpan.FromMilliseconds(150));

        act.Should().Throw<SourceFetchException>().WithMessage("*timed out*");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(1500));
    }

    [Fact]
    public void DrainAndWait_DescendantHoldingPipeOpen_CancelsPromptly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartPipeHoldingDescendantProcess("2");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var sw = Stopwatch.StartNew();
        var act = () => SourceFetch.DrainAndWait(process, TimeSpan.FromSeconds(30), cts.Token);

        act.Should().Throw<OperationCanceledException>();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(1500));
    }

    [Fact]
    public void DrainAndWaitForBuild_StalledProcess_ThrowsOnCancellationAndKillsProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartSleepProcess("3");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var act = () => UserProjectBuilder.DrainAndWaitForBuild(process, TimeSpan.FromSeconds(30), cts.Token);

        act.Should().Throw<OperationCanceledException>();
        process.HasExited.Should().BeTrue();
    }

    [Fact]
    public void DrainAndWait_StalledProcess_ThrowsOnCancellationAndKillsProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartSleepProcess("3");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var act = () => SourceFetch.DrainAndWait(process, TimeSpan.FromSeconds(30), cts.Token);

        act.Should().Throw<OperationCanceledException>();
        process.HasExited.Should().BeTrue();
    }

    [Fact]
    public void ClonePinned_AlreadyCancelledToken_ThrowsBeforeInvokingGit()
    {
        var called = false;
        var fetch = new SourceFetch((_, _) => { called = true; return new ProcessResult(0, "", ""); });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var dir = Directory.CreateTempSubdirectory("ccnet-fetch-cancel");
        try
        {
            var target = new PinnedSourceTarget("https://github.com/x/y.git", ValidSha, dir.FullName);
            var act = () => fetch.ClonePinned(target, cts.Token);

            act.Should().Throw<OperationCanceledException>();
            called.Should().BeFalse("git must not be invoked after cancellation");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Harness_AlreadyCancelledToken_CancelsDuringSourceFetchAndRecordsSourcePhase()
    {
        var gitCalled = false;
        var root = Directory.CreateTempSubdirectory("ccnet-harness-fetch-cancel");
        try
        {
            var env = CreateMinimalHarnessEnv();
            var options = CreateHarnessOptions(root, env, new SourceFetch((_, _) =>
            {
                gitCalled = true;
                return new ProcessResult(0, "", "");
            }));

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var exit = await new Harness(options).RunAsync(env, cts.Token);

            exit.Should().Be(Harness.ExitCancelled);
            gitCalled.Should().BeFalse();
            var terminal = EventJournal.Read(Path.Join(options.WorkDir, EventJournal.FileName)).Last();
            terminal["status"]!.GetValue<string>().Should().Be("cancelled");
            terminal["phase"]!.GetValue<string>().Should().Be("source");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Harness_CancelledDuringBuild_CancelsBuildAndRecordsBuildPhase()
    {
        var buildCalled = false;
        var root = Directory.CreateTempSubdirectory("ccnet-harness-build-cancel");
        try
        {
            var env = CreateMinimalHarnessEnv();
            using var cts = new CancellationTokenSource();
            var options = CreateHarnessOptions(root, env, new SourceFetch((args, _) =>
            {
                if (args is ["rev-parse", "HEAD"])
                {
                    cts.Cancel();
                    return new ProcessResult(0, ValidSha + "\n", "");
                }

                return new ProcessResult(0, "", "");
            }));
            options.ProjectBuilder = new UserProjectBuilder((_, _) =>
            {
                buildCalled = true;
                return new ProcessResult(0, "", "");
            });

            var exit = await new Harness(options).RunAsync(env, cts.Token);

            exit.Should().Be(Harness.ExitCancelled);
            buildCalled.Should().BeFalse();
            var terminal = EventJournal.Read(Path.Join(options.WorkDir, EventJournal.FileName)).Last();
            terminal["status"]!.GetValue<string>().Should().Be("cancelled");
            terminal["phase"]!.GetValue<string>().Should().Be("build");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static HarnessOptions CreateHarnessOptions(
        DirectoryInfo root,
        Dictionary<string, string?> env,
        SourceFetch sourceFetch) => new()
    {
        SourceRoot = Path.Join(root.FullName, "src"),
        BuildOutput = Path.Join(root.FullName, "build"),
        WorkDir = Path.Join(root.FullName, "out"),
        SourceFetch = sourceFetch,
        ClientFactory = (_, _) => new object(),
        UploaderFactory = prefix => new ArtifactUploader(prefix, (_, _, _) => { }),
        MutableEnv = env,
        StripEnvironment = true,
    };

    private static Dictionary<string, string?> CreateMinimalHarnessEnv() => new(StringComparer.Ordinal)
    {
        ["CUSTOMCODE_RUNTIME"] = "dotnet",
        ["CUSTOMCODE_REPO_URL"] = "https://github.com/honua-io/example.git",
        ["CUSTOMCODE_GIT_REF"] = ValidSha,
        ["CUSTOMCODE_ENTRYPOINT"] = "MyTool::My.Namespace.Tool",
        ["CUSTOMCODE_DEPS_MANIFEST"] = "tool/MyTool.csproj",
        ["CUSTOMCODE_PARAMS_JSON"] = "{}",
        ["CUSTOMCODE_OUTPUT_PREFIX"] = "s3://bucket/outputs/job-1",
        ["HONUA_BASE_URL"] = "https://api.honua.test",
        ["HONUA_JOB_TOKEN"] = "scoped-token",
    };

    private static Process StartSleepProcess(string seconds)
        => StartRedirectedProcess("sleep", seconds);

    private static Process StartPipeHoldingDescendantProcess(string seconds)
        => StartRedirectedProcess("/bin/sh", "-c", $"sleep {seconds} & exit 0");

    private static Process StartRedirectedProcess(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        return Process.Start(psi)!;
    }
}
