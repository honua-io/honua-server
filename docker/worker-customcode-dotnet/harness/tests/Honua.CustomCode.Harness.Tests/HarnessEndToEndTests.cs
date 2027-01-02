// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.CustomCode.Harness;
using Honua.CustomCode.Sdk;
using Xunit;

namespace Honua.CustomCode.Harness.Tests;

// Tool types used by the E2E tests are TOP-LEVEL (not nested) so their CLR full names
// are dotted (Namespace.Type), matching the "Assembly::Namespace.Type" entrypoint form
// the harness validates and loads.
public sealed class ProbeTool : IGeoprocessingTool
{
    // Set by the test before the run; the tool records what it observed.
    // Intentionally static: the harness activates this type via reflection
    // (EntrypointLoader/Activator.CreateInstance) with a parameterless constructor, so
    // there is no seam to inject per-test state or read back a per-instance result —
    // these statics are the only channel between the test and the activated instance.
    public static IDictionary<string, string?>? ObservedEnv;
    public static object? ObservedClient;
    public static bool? TokenPresentAtExecute;
    public static string? ArtifactToWrite;

    public static void Reset(IDictionary<string, string?>? env = null, string? artifactToWrite = null)
    {
        ObservedEnv = env;
        ObservedClient = null;
        TokenPresentAtExecute = null;
        ArtifactToWrite = artifactToWrite;
    }

    public Task<GpResult> ExecuteAsync(GpContext context, CancellationToken cancellationToken)
    {
        RecordExecution(context);

        if (ArtifactToWrite is not null)
        {
            // False positive: ArtifactToWrite is always a test-set relative literal
            // (e.g. "out.geojson"), never rooted.
            var path = Path.Join(context.WorkDirectory, ArtifactToWrite);
            File.WriteAllText(path, "result-bytes");
            context.Output.AddArtifact(ArtifactToWrite, path);
        }

        context.Progress.Report(100.0, "done");
        return Task.FromResult(GpResult.Succeeded("probe ok"));
    }

    private static void RecordExecution(GpContext context)
    {
        ObservedClient = context.Client;
        // At execute time the credential env must already be scrubbed.
        TokenPresentAtExecute = ObservedEnv is not null && ObservedEnv.ContainsKey("HONUA_JOB_TOKEN");
    }
}

public sealed class FailingTool : IGeoprocessingTool
{
    public Task<GpResult> ExecuteAsync(GpContext context, CancellationToken cancellationToken)
        => Task.FromResult(GpResult.Failed("nope"));
}

public sealed class ThrowingTool : IGeoprocessingTool
{
    public Task<GpResult> ExecuteAsync(GpContext context, CancellationToken cancellationToken)
        => throw new InvalidOperationException("boom");
}

public sealed class CancellingTool : IGeoprocessingTool
{
    public Task<GpResult> ExecuteAsync(GpContext context, CancellationToken cancellationToken)
        => throw new OperationCanceledException();
}

[Collection("ProbeTool")]
public sealed class HarnessEndToEndTests
{
    private const string ValidSha = "0123456789abcdef0123456789abcdef01234567";

    private static HarnessOptions BuildOptions(
        IDictionary<string, string?> env,
        out List<(string Bucket, string Key, string Path)> uploads)
    {
        var workRoot = Directory.CreateTempSubdirectory("ccnet-e2e");
        var capturedUploads = new List<(string, string, string)>();
        uploads = capturedUploads;

        // Stage the user .csproj so UserProjectBuilder's real path/existence checks pass;
        // the injected dotnet runner below stubs the actual compile.
        // Path.Combine args below are a temp-dir root plus literal relative segments; no
        // rooted-segment risk (cs/path-combine false positive).
        var sourceRoot = Path.Join(workRoot.FullName, "src");
        Directory.CreateDirectory(Path.Join(sourceRoot, "tool"));
        File.WriteAllText(Path.Join(sourceRoot, "tool", "MyTool.csproj"), "<Project />");

        return new HarnessOptions
        {
            SourceRoot = Path.Join(workRoot.FullName, "src"),
            BuildOutput = Path.Join(workRoot.FullName, "build"),
            WorkDir = Path.Join(workRoot.FullName, "out"),
            // Fake git: succeed, and report HEAD == requested SHA.
            SourceFetch = new SourceFetch((args, _) =>
                args is ["rev-parse", "HEAD"] ? new ProcessResult(0, ValidSha, "") : new ProcessResult(0, "", "")),
            // Fake build: just succeed (the loader is also injected, so no real assembly is needed).
            ProjectBuilder = new UserProjectBuilder((_, _) => new ProcessResult(0, "build ok", "")),
            // The entrypoint loader resolves tool types from THIS test assembly.
            EntrypointLoader = new EntrypointLoader(_ => typeof(HarnessEndToEndTests).Assembly),
            // Fake scoped-client factory: records that it was called with the token.
            ClientFactory = (_, token) => new TestScopedClient(token),
            // Fake uploader records puts.
            UploaderFactory = prefix => new ArtifactUploader(prefix, (b, k, p) => capturedUploads.Add((b, k, p))),
            MutableEnv = env,
            StripEnvironment = true,
        };
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Run_MissingFinalJournalCannotReportSuccess()
    {
        var env = JobEnv();
        ProbeTool.Reset(env);
        var options = BuildOptions(env, out _);
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ProbeTool).FullName}";
        options.UploaderFactory = prefix => new ArtifactUploader(prefix, (_, key, _) =>
        {
            if (key.EndsWith(EventJournal.FileName, StringComparison.Ordinal))
            {
                throw new IOException("broker unavailable");
            }
        });
        (await new Harness(options).RunAsync(env)).Should().Be(Harness.ExitHarnessError);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Run_ExpiredQueueBudgetRefusesSourceBeforeUserCode()
    {
        var env = JobEnv();
        env["HONUA_JOB_START_DEADLINE"] = "1";
        var options = BuildOptions(env, out _);
        options.SourceFetch = new SourceFetch((_, _) => throw new InvalidOperationException("user source must not execute"));
        (await new Harness(options).RunAsync(env)).Should().Be(Harness.ExitHarnessError);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Run_RedemptionCode_IsExchangedOnceAndTheClientUsesTheCapability()
    {
        var env = JobEnv();
        env.Remove("HONUA_JOB_TOKEN");
        env["HONUA_JOB_REDEMPTION_CODE"] = new string('c', 64);
        env["HONUA_JOB_ID"] = "job-1";
        env["HONUA_JOB_ATTEMPT"] = "1";
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ProbeTool).FullName}";
        ProbeTool.Reset(env);
        var options = BuildOptions(env, out _);
        var redemptions = new List<(RedemptionTarget Target, string Code)>();
        options.CapabilityRedeemer = (target, code) =>
        {
            redemptions.Add((target, code));
            return "redeemed-capability";
        };

        (await new Harness(options).RunAsync(env)).Should().Be(Harness.ExitOk);

        redemptions.Should().Equal((new RedemptionTarget("https://api.honua.test", "job-1", "1"), new string('c', 64)));
        ProbeTool.ObservedClient.Should().BeOfType<TestScopedClient>().Which.Token.Should().Be("redeemed-capability");
        env.Should().NotContainKey("HONUA_JOB_REDEMPTION_CODE");
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Run_RefusedRedemption_NeverFetchesSource()
    {
        var env = JobEnv();
        env.Remove("HONUA_JOB_TOKEN");
        env["HONUA_JOB_REDEMPTION_CODE"] = new string('c', 64);
        var options = BuildOptions(env, out _);
        options.CapabilityRedeemer = (_, _) => throw new InvalidOperationException("Job capability redemption refused (HTTP 401).");
        options.SourceFetch = new SourceFetch((_, _) => throw new InvalidOperationException("user source must not execute"));

        (await new Harness(options).RunAsync(env)).Should().Be(Harness.ExitHarnessError);
    }

    private sealed class TestScopedClient(string token)
    {
        public string Token { get; } = token;
    }

    private static Dictionary<string, string?> JobEnv() => new(StringComparer.Ordinal)
    {
        ["CUSTOMCODE_RUNTIME"] = "dotnet",
        ["CUSTOMCODE_REPO_URL"] = "https://github.com/honua-io/example.git",
        ["CUSTOMCODE_GIT_REF"] = ValidSha,
        ["CUSTOMCODE_ENTRYPOINT"] = "MyTool::My.Namespace.BufferTool",
        ["CUSTOMCODE_DEPS_MANIFEST"] = "tool/MyTool.csproj",
        ["CUSTOMCODE_PARAMS_JSON"] = """{"wkt":"POINT (1 1)"}""",
        ["CUSTOMCODE_OUTPUT_PREFIX"] = "s3://bucket/outputs/job-1",
        ["HONUA_BASE_URL"] = "https://api.honua.test",
        ["HONUA_JOB_TOKEN"] = "scoped-token",
        ["AWS_CONTAINER_CREDENTIALS_RELATIVE_URI"] = "/v2/credentials/abc",
    };

    [Fact]
    public async Task Run_HappyPath_StripsCredsBeforeTool_BuildsClient_UploadsArtifact_ReturnsOk()
    {
        var env = JobEnv();
        ProbeTool.Reset(env, "out.geojson");

        var options = BuildOptions(env, out var uploads);
        // Point the entrypoint at the probe tool living in this test assembly.
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ProbeTool).FullName}";

        var harness = new Harness(options);
        var exit = await harness.RunAsync(env);

        exit.Should().Be(Harness.ExitOk);

        // The scoped client was constructed from the token (and handed to the tool).
        ProbeTool.ObservedClient.Should().BeOfType<TestScopedClient>()
            .Which.Token.Should().Be("scoped-token");

        // The credential env was scrubbed BEFORE the tool ran.
        ProbeTool.TokenPresentAtExecute.Should().BeFalse();
        env.Should().NotContainKey("HONUA_JOB_TOKEN");
        env.Should().NotContainKey("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI");
        env.Should().ContainKey("HONUA_BASE_URL"); // non-credential env preserved.

        // The artifact was uploaded under the per-job prefix, then the event journal.
        uploads.Should().HaveCount(2);
        uploads[0].Key.Should().Be("outputs/job-1/out.geojson");
        uploads[1].Key.Should().Be("outputs/job-1/honua-events.v1.jsonl");
        var events = EventJournal.Read(uploads[1].Path).ToList();
        events.Select(e => e["kind"]!.GetValue<string>()).Where(k => k == "phase").Should().HaveCount(6);
        events.Where(e => e["kind"]!.GetValue<string>() == "phase").Select(e => e["phase"]!.GetValue<string>())
            .Should().Equal("inputs", "client", "source", "build", "execute", "upload");
        events.Should().Contain(e => e["kind"]!.GetValue<string>() == "progress" && e["percent"]!.GetValue<double>() == 100.0);
        events.Should().Contain(e => e["kind"]!.GetValue<string>() == "artifact" && e["artifact"]!["name"]!.GetValue<string>() == "out.geojson");
        events[^1]["kind"]!.GetValue<string>().Should().Be("terminal");
        events[^1]["status"]!.GetValue<string>().Should().Be("succeeded");
        events[^1]["exitCode"]!.GetValue<int>().Should().Be(0);
        events.Should().OnlyContain(e => e["attempt"]!.GetValue<string>() == "1");
    }

    [Fact]
    public async Task Run_EventsPathAndAttempt_ComeFromEnvironment()
    {
        var env = JobEnv();
        ProbeTool.Reset(env);
        var options = BuildOptions(env, out _);
        var eventsPath = Path.Join(Path.GetDirectoryName(options.WorkDir)!, "evidence", "ev.jsonl");
        env["CUSTOMCODE_EVENTS_PATH"] = eventsPath;
        env["AWS_BATCH_JOB_ATTEMPT"] = "3";
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ProbeTool).FullName}";

        var exit = await new Harness(options).RunAsync(env);

        exit.Should().Be(Harness.ExitOk);
        var events = EventJournal.Read(eventsPath).ToList();
        events.Should().NotBeEmpty().And.OnlyContain(e => e["attempt"]!.GetValue<string>() == "3");
    }

    [Fact]
    public async Task Run_BadInputs_ReturnsHarnessError()
    {
        var env = JobEnv();
        env["CUSTOMCODE_GIT_REF"] = "main"; // not a SHA
        var options = BuildOptions(env, out _);

        var exit = await new Harness(options).RunAsync(env);

        exit.Should().Be(Harness.ExitHarnessError);
    }

    [Fact]
    public async Task Run_ToolReportsFailure_ReturnsToolFailed()
    {
        var env = JobEnv();
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(FailingTool).FullName}";
        var options = BuildOptions(env, out _);
        options.EntrypointLoader = new EntrypointLoader(_ => typeof(HarnessEndToEndTests).Assembly);

        var exit = await new Harness(options).RunAsync(env);

        exit.Should().Be(Harness.ExitToolFailed);
    }

    [Fact]
    public async Task Run_ToolThrows_ReturnsToolFailed()
    {
        var env = JobEnv();
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ThrowingTool).FullName}";
        var options = BuildOptions(env, out var uploads);
        options.EntrypointLoader = new EntrypointLoader(_ => typeof(HarnessEndToEndTests).Assembly);

        var exit = await new Harness(options).RunAsync(env);

        exit.Should().Be(Harness.ExitToolFailed);
        uploads.Should().ContainSingle(item => item.Item2.EndsWith(EventJournal.FileName, StringComparison.Ordinal));
        var events = EventJournal.Read(Path.Join(options.WorkDir, EventJournal.FileName)).ToList();
        events[^2]["kind"]!.GetValue<string>().Should().Be("failure");
        events[^2]["error"]!["type"]!.GetValue<string>().Should().Be(nameof(InvalidOperationException));
        events[^1]["kind"]!.GetValue<string>().Should().Be("terminal");
        events[^1]["status"]!.GetValue<string>().Should().Be("failed");
        events[^1]["phase"]!.GetValue<string>().Should().Be("execute");
    }

    [Fact]
    public async Task Run_Cancelled_ReturnsCancelled()
    {
        var env = JobEnv();
        env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(CancellingTool).FullName}";
        var options = BuildOptions(env, out _);
        options.EntrypointLoader = new EntrypointLoader(_ => typeof(HarnessEndToEndTests).Assembly);

        var exit = await new Harness(options).RunAsync(env);

        exit.Should().Be(Harness.ExitCancelled);
        var events = EventJournal.Read(Path.Join(options.WorkDir, EventJournal.FileName)).ToList();
        events[^1]["kind"]!.GetValue<string>().Should().Be("terminal");
        events[^1]["status"]!.GetValue<string>().Should().Be("cancelled");
        events[^1]["exitCode"]!.GetValue<int>().Should().Be(Harness.ExitCancelled);
    }
}
