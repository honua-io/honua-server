// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class ProcessOutputLimitTests
{
    [UnitTheory]
    [InlineData("process", 32, "\n")]
    [InlineData("docker", 32, "\n")]
    [InlineData("process", BoundedProcessOutputBuffer.DefaultMaxOutputChars, "\n")]
    [InlineData("docker", BoundedProcessOutputBuffer.DefaultMaxOutputChars, "\n")]
    [InlineData("process", BoundedProcessOutputBuffer.DefaultMaxOutputChars + 1, "\n")]
    [InlineData("docker", BoundedProcessOutputBuffer.DefaultMaxOutputChars + 1, "\n")]
    [InlineData("process", BoundedProcessOutputBuffer.DefaultMaxOutputChars, "")]
    [InlineData("docker", BoundedProcessOutputBuffer.DefaultMaxOutputChars, "")]
    [InlineData("process", BoundedProcessOutputBuffer.DefaultMaxOutputChars + 1, "")]
    [InlineData("docker", BoundedProcessOutputBuffer.DefaultMaxOutputChars + 1, "")]
    public async Task RunAsync_StructuredOutputAtCaptureBoundary_RejectsOnlyOverflow(string runnerKind, int outputLength, string terminator)
    {
        var path = Path.GetTempFileName();
        try
        {
            var output = new string('x', outputLength - terminator.Length) + terminator;
            await File.WriteAllTextAsync(path, output);
            var encodedPath = Convert.ToBase64String(Encoding.Unicode.GetBytes(path));
            var readScript = "[Console]::Out.Write([IO.File]::ReadAllText([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('" + encodedPath + "'))))";
            var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(readScript));
            var (tool, arguments) = OperatingSystem.IsWindows()
                ? ("powershell.exe", (IReadOnlyList<string>)["-NoProfile", "-NonInteractive", "-EncodedCommand", encodedScript])
                : ("/bin/cat", (IReadOnlyList<string>)[path]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = runnerKind == "docker"
                ? await new ProcessDockerCommandInvoker(NullLogger<ProcessDockerCommandInvoker>.Instance)
                    .RunAsync(tool, arguments, null, timeout.Token)
                : await new ProcessGdalCommandRunner(
                    Options.Create(new GdalHardeningOptions()), Options.Create(new AwsS3Options()),
                    Options.Create(new AzureBlobOptions()), NullLogger<ProcessGdalCommandRunner>.Instance)
                    .RunAsync(tool, arguments, Path.GetTempPath(), timeout.Token);

            if (outputLength > BoundedProcessOutputBuffer.DefaultMaxOutputChars)
            {
                result.Succeeded.Should().BeFalse();
                result.StandardOutput.Should().BeEmpty();
                result.StandardError.Should().Be("GDAL command standard output exceeded the capture limit.");
            }
            else
            {
                result.Succeeded.Should().BeTrue();
                result.StandardOutput.Should().Be(output);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTheory]
    [InlineData("process")]
    [InlineData("docker")]
    public async Task RunAsync_DescendantHoldsOutputOpen_ObservesCancellation(string runnerKind)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var marker = Path.GetTempFileName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        IReadOnlyList<string> arguments =
            ["-c", "sleep 30 2>/dev/null & echo $! $$ > \"$1\"", "sh", marker];
        Func<Task> run = async () =>
        {
            if (runnerKind == "docker")
            {
                await new ProcessDockerCommandInvoker(NullLogger<ProcessDockerCommandInvoker>.Instance)
                    .RunAsync("/bin/sh", arguments, null, timeout.Token);
            }
            else
            {
                await new ProcessGdalCommandRunner(
                        Options.Create(new GdalHardeningOptions()), Options.Create(new AwsS3Options()),
                        Options.Create(new AzureBlobOptions()), NullLogger<ProcessGdalCommandRunner>.Instance)
                    .RunAsync("/bin/sh", arguments, Path.GetTempPath(), timeout.Token);
            }
        };
        try
        {
            var running = run();
            await WaitForParentExitAsync(marker, timeout.Token);
            await timeout.CancelAsync();
            Func<Task> complete = () => running.WaitAsync(TimeSpan.FromSeconds(2));
            await complete.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            KillDescendant(marker);
            File.Delete(marker);
        }
    }

    private static void KillDescendant(string marker)
    {
        var ids = File.ReadAllText(marker).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length == 0)
        {
            return;
        }
        try
        {
            using var child = Process.GetProcessById(int.Parse(ids[0], CultureInfo.InvariantCulture));
            child.Kill();
        }
        catch (ArgumentException)
        {
            return;
        }
    }

    private static async Task WaitForParentExitAsync(string marker, CancellationToken cancellationToken)
    {
        while (new FileInfo(marker).Length == 0)
        {
            await Task.Delay(10, cancellationToken);
        }
        var ids = (await File.ReadAllTextAsync(marker, cancellationToken)).Split(' ');
        try
        {
            using var parent = Process.GetProcessById(int.Parse(ids[1], CultureInfo.InvariantCulture));
            await parent.WaitForExitAsync(cancellationToken);
        }
        catch (ArgumentException)
        {
            return;
        }
    }

    [UnitTest]
    public void FromProcessOutput_FailedCommandWithOverflow_PreservesFailureDetails()
    {
        var stdout = new BoundedProcessOutputBuffer(1);
        stdout.AppendLine("overflow");
        var stderr = new BoundedProcessOutputBuffer();
        stderr.AppendLine("command failed");

        var result = GdalCommandResult.FromProcessOutput(42, stdout, stderr);

        result.ExitCode.Should().Be(42);
        result.StandardOutput.Should().BeEmpty();
        result.StandardError.Should().StartWith("command failed");
        result.StandardError.Should().Contain("exceeded the capture limit");
    }

}
