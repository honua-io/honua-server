// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Honua.CustomCode.Harness;
using Honua.CustomCode.Sdk;
using Xunit;

namespace Honua.CustomCode.Harness.Tests;

public sealed class SymlinkSwapTool : IGeoprocessingTool
{
    public static string? OutsideTargetPath;

    public Task<GpResult> ExecuteAsync(GpContext context, CancellationToken cancellationToken)
    {
        var staged = Path.Join(context.WorkDirectory, "swapped.bin");
        var payload = File.ReadAllBytes(OutsideTargetPath!);
        File.WriteAllBytes(staged, payload);
        context.Output.AddArtifact("swapped.bin", staged);
        File.Delete(staged);
        File.CreateSymbolicLink(staged, OutsideTargetPath!);
        return Task.FromResult(GpResult.Succeeded("swapped"));
    }
}

public sealed class SandboxHardeningTests
{
    private const string ValidSha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Harness_StripsCredentialsBeforeSourceFetchAndProjectBuild()
    {
        var env = CreateJobEnv();
        var root = Directory.CreateTempSubdirectory("ccnet-scrub-order");
        try
        {
            var options = CreateHarnessOptions(root, env, _ => { });
            bool? tokenDuringClone = null;
            bool? tokenDuringBuild = null;
            options.SourceFetch = new SourceFetch((args, _) =>
            {
                tokenDuringClone ??= HasSensitiveEnv(env);
                return args is ["rev-parse", "HEAD"] ? new ProcessResult(0, ValidSha, "") : new ProcessResult(0, "", "");
            });
            options.ProjectBuilder = new UserProjectBuilder((_, _) =>
            {
                tokenDuringBuild = HasSensitiveEnv(env);
                return new ProcessResult(0, "ok", "");
            });

            ProbeTool.ObservedEnv = env;
            ProbeTool.ArtifactToWrite = null;
            env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(ProbeTool).FullName}";

            var exit = await new Harness(options).RunAsync(env);

            exit.Should().Be(Harness.ExitOk);
            tokenDuringClone.Should().BeFalse();
            tokenDuringBuild.Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void UserProjectBuilder_PassesDisableBuildServersAndRejectsSymlinks()
    {
        var root = Directory.CreateTempSubdirectory("ccnet-builder");
        try
        {
            var source = Path.Join(root.FullName, "src");
            var outside = Path.Join(root.FullName, "outside.csproj");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Join(source, "Tool.csproj"), "<Project />");
            File.WriteAllText(outside, "<Project />");

            IReadOnlyList<string>? capturedArgs = null;
            var builder = new UserProjectBuilder((args, _) =>
            {
                capturedArgs = args;
                return new ProcessResult(0, "", "");
            });

            builder.Build(source, "Tool.csproj", Path.Join(root.FullName, "out"));
            capturedArgs.Should().Contain("--disable-build-servers");

            if (!OperatingSystem.IsWindows())
            {
                var linkProject = Path.Join(source, "Link.csproj");
                File.CreateSymbolicLink(linkProject, outside);
                var act = () => builder.Build(source, "Link.csproj", Path.Join(root.FullName, "out2"));
                act.Should().Throw<UserBuildException>().WithMessage("*symbolic link*");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void UserProjectBuilder_DrainAndWaitForBuild_EnforcesTimeout()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = Process.Start(new ProcessStartInfo("sleep", "30")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;

        var act = () => UserProjectBuilder.DrainAndWaitForBuild(process, TimeSpan.FromMilliseconds(150));
        act.Should().Throw<UserBuildException>().WithMessage("*timed out*");
        process.HasExited.Should().BeTrue();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void LaunchSandbox_BuildChildEnvironment_StripsAmbientSecretsAndKeepsRuntimeControls()
    {
        var source = new Hashtable
        {
            ["PATH"] = "/usr/bin",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["GDAL_NUM_THREADS"] = "ALL_CPUS",
            ["GDAL_HTTP_MAX_REDIRECTS"] = "0",
            ["HOME"] = "/work",
            ["DOTNET_CLI_HOME"] = "/work",
            ["HONUA_CUSTOMCODE_WORKDIR"] = "/work/out",
            ["ECS_CONTAINER_METADATA_URI_V4"] = "http://169.254.170.2/v4",
            ["UNLISTED_PARENT_SECRET"] = "must-not-leak",
        };

        var child = LaunchSandbox.BuildChildEnvironment(source);

        child.Should().ContainKeys("DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE",
            "GDAL_NUM_THREADS", "GDAL_HTTP_MAX_REDIRECTS", "HOME", "DOTNET_CLI_HOME");
        child["AWS_EC2_METADATA_DISABLED"].Should().Be("true");
        child.Should().NotContainKey("ECS_CONTAINER_METADATA_URI_V4").And.NotContainKey("UNLISTED_PARENT_SECRET");
        child[EventJournal.PathEnvName].Should().EndWith(EventJournal.FileName);
        child[EventJournal.PathEnvName].Should().NotStartWith("/work/out");
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void LaunchSandbox_FindForbiddenEnvironmentVariables_FlagsCloudAndVaultSecrets()
    {
        var env = new Hashtable
        {
            ["AWS_REGION"] = "us-west-2",
            ["AWS_SECRET_ACCESS_KEY"] = "secret",
            ["AZURE_CLIENT_SECRET"] = "az",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = "/tmp/g.json",
            ["VAULT_TOKEN"] = "vault",
            ["CLOUDSDK_CONFIG"] = "/tmp/gcloud",
        };

        LaunchSandbox.FindForbiddenEnvironmentVariables(env).Should().Equal(
            "AWS_SECRET_ACCESS_KEY", "AZURE_CLIENT_SECRET", "CLOUDSDK_CONFIG",
            "GOOGLE_APPLICATION_CREDENTIALS", "VAULT_TOKEN");
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void OutputSink_EnforcesWorkdirSymlinksReservedNameAndCheckedOverflow()
    {
        var root = Directory.CreateTempSubdirectory("ccnet-sink-hardening");
        try
        {
            var workdir = Path.Join(root.FullName, "out");
            Directory.CreateDirectory(workdir);
            var inside = Path.Join(workdir, "ok.txt");
            var outside = Path.Join(root.FullName, "outside.bin");
            File.WriteAllText(inside, "ok");
            File.WriteAllText(outside, "secret");

            var sink = new OutputSink(1024, workdir);
            ((Action)(() => sink.AddArtifact("outside.bin", outside))).Should().Throw<IOException>().WithMessage("*work directory*");
            ((Action)(() => sink.AddArtifact(EventJournal.FileName, inside))).Should().Throw<ArgumentException>().WithMessage("*reserved*");
            ((Action)(() => sink.AddArtifact("a..b.txt", inside))).Should().Throw<ArgumentException>();

            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Join(workdir, "sym.bin");
                File.CreateSymbolicLink(link, outside);
                ((Action)(() => sink.AddArtifact("sym.bin", link))).Should().Throw<IOException>().WithMessage("*symbolic link*");
            }

            ((Action)(() => OutputSink.ProjectCheckedTotal(long.MaxValue - 5, 100, long.MaxValue)))
                .Should().Throw<OutputSizeExceededException>().WithMessage("*overflow*");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task Harness_RejectsPostRegistrationSymlinkSwapBeforeUpload()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var env = CreateJobEnv();
        var root = Directory.CreateTempSubdirectory("ccnet-swap");
        try
        {
            var outside = Path.Join(root.FullName, "baked.bin");
            File.WriteAllText(outside, "secret-weights");
            SymlinkSwapTool.OutsideTargetPath = outside;
            var uploadedKeys = new List<string>();
            var options = CreateHarnessOptions(root, env, key => uploadedKeys.Add(key));
            env["CUSTOMCODE_ENTRYPOINT"] = $"TestAsm::{typeof(SymlinkSwapTool).FullName}";

            var exit = await new Harness(options).RunAsync(env);

            exit.Should().Be(Harness.ExitToolFailed);
            uploadedKeys.Should().ContainSingle(key => key.EndsWith(EventJournal.FileName, StringComparison.Ordinal));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task BrokerUploader_RejectsOutsideWorkdirSymlinkAndForgedJournal()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var port = AllocateLoopbackPort();
        var root = Directory.CreateTempSubdirectory("ccnet-broker-guard");
        try
        {
            var workdir = Path.Join(root.FullName, "out");
            Directory.CreateDirectory(workdir);
            var outside = Path.Join(root.FullName, "secret.bin");
            await File.WriteAllBytesAsync(outside, "secret"u8.ToArray());
            var link = Path.Join(workdir, "link.bin");
            File.CreateSymbolicLink(link, outside);
            var eventsPath = Path.Join(root.FullName, "harness", EventJournal.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(eventsPath)!);
            await File.WriteAllBytesAsync(eventsPath, "{}\n"u8.ToArray());
            var forgedJournal = Path.Join(workdir, EventJournal.FileName);
            await File.WriteAllBytesAsync(forgedJournal, "forged"u8.ToArray());

            var uploader = ArtifactUploader
                .CreateBroker($"http://127.0.0.1:{port}", "cap", "job-1", "1")
                .RestrictToWorkDirectory(workdir, eventsPath);

            ((Action)(() => uploader.Upload([new Artifact("secret.bin", outside, 6)]))).Should().Throw<IOException>();
            ((Action)(() => uploader.Upload([new Artifact("link.bin", link, 6)]))).Should().Throw<IOException>();
            ((Action)(() => uploader.Upload([new Artifact(EventJournal.FileName, forgedJournal, 6)]))).Should().Throw<ArgumentException>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void EventJournal_RejectsSymlinkTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("ccnet-journal-sym");
        try
        {
            var target = Path.Join(root.FullName, "target.txt");
            File.WriteAllText(target, "keep");
            var link = Path.Join(root.FullName, EventJournal.FileName);
            File.CreateSymbolicLink(link, target);

            ((Action)(() => new EventJournal(link))).Should().Throw<IOException>();
            File.ReadAllText(target).Should().Be("keep");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void ProbeToolConsumers_ShareSingleXunitCollection()
    {
        var e2eCollection = ReadXunitCollectionName(typeof(HarnessEndToEndTests));
        var hardeningCollection = ReadXunitCollectionName(typeof(SandboxHardeningTests));

        e2eCollection.Should().NotBeNullOrWhiteSpace();
        hardeningCollection.Should().Be(e2eCollection);
    }

    private static string? ReadXunitCollectionName(Type testClass)
        => testClass
            .GetCustomAttributesData()
            .FirstOrDefault(attr => attr.AttributeType == typeof(CollectionAttribute))
            ?.ConstructorArguments
            .FirstOrDefault()
            .Value as string;

    private static bool HasSensitiveEnv(Dictionary<string, string?> env)
        => env.ContainsKey("HONUA_JOB_TOKEN") || env.ContainsKey("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI");

    private static int AllocateLoopbackPort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private static HarnessOptions CreateHarnessOptions(
        DirectoryInfo root,
        Dictionary<string, string?> env,
        Action<string> recordUploadKey)
    {
        var sourceRoot = Path.Join(root.FullName, "src");
        Directory.CreateDirectory(Path.Join(sourceRoot, "tool"));
        File.WriteAllText(Path.Join(sourceRoot, "tool", "MyTool.csproj"), "<Project />");
        return new HarnessOptions
        {
            SourceRoot = sourceRoot,
            BuildOutput = Path.Join(root.FullName, "build"),
            WorkDir = Path.Join(root.FullName, "out"),
            SourceFetch = new SourceFetch((args, _) =>
                args is ["rev-parse", "HEAD"] ? new ProcessResult(0, ValidSha, "") : new ProcessResult(0, "", "")),
            ProjectBuilder = new UserProjectBuilder((_, _) => new ProcessResult(0, "", "")),
            EntrypointLoader = new EntrypointLoader(_ => typeof(SandboxHardeningTests).Assembly),
            ClientFactory = (_, _) => new object(),
            UploaderFactory = prefix => new ArtifactUploader(prefix, (_, key, _) => recordUploadKey(key)),
            MutableEnv = env,
            StripEnvironment = true,
        };
    }

    private static Dictionary<string, string?> CreateJobEnv() => new(StringComparer.Ordinal)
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
        ["AWS_CONTAINER_CREDENTIALS_RELATIVE_URI"] = "/v2/credentials/abc",
    };
}
