// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Subprocesses;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;

namespace Honua.Worker.Gdal.Tests;

public sealed class BoundedProcessOutputBufferTests
{
    [UnitTest]
    public void AppendLine_WithinLimit_PreservesAllLinesWithoutTruncation()
    {
        var buffer = new BoundedProcessOutputBuffer(maxChars: 128);

        buffer.AppendLine("line-1");
        buffer.AppendLine("line-2");
        buffer.AppendLine(null);

        buffer.Truncated.Should().BeFalse();
        buffer.ToString().Should().Be($"line-1{Environment.NewLine}line-2{Environment.NewLine}");
    }

    [UnitTest]
    public void AppendLine_WhenOutputExceedsLimit_TruncatesWithMarkerAndBoundsLength()
    {
        const int limit = 64;
        var buffer = new BoundedProcessOutputBuffer(maxChars: limit);

        for (var i = 0; i < 1000; i++)
        {
            buffer.AppendLine("0123456789abcdef0123456789abcdef");
        }

        buffer.Truncated.Should().BeTrue();
        var text = buffer.ToString();
        text.Should().EndWith(BoundedProcessOutputBuffer.TruncationMarker);
        text.Length.Should().BeLessThanOrEqualTo(
            limit + Environment.NewLine.Length + BoundedProcessOutputBuffer.TruncationMarker.Length);
    }

    [UnitTest]
    public void AppendLine_WithoutTruncationMarker_OmitsMarkerAndBoundsLength()
    {
        const int limit = 64;
        var buffer = BoundedProcessOutputBuffer.CreateWithoutTruncationMarker(maxChars: limit);

        for (var i = 0; i < 1000; i++)
        {
            buffer.AppendLine("{\"key\":\"0123456789abcdef0123456789abcdef\"}");
        }

        buffer.Truncated.Should().BeTrue();
        var text = buffer.ToString();
        text.Should().NotContain(BoundedProcessOutputBuffer.TruncationMarker);
        text.Length.Should().BeLessThanOrEqualTo(limit);
    }
    [UnitTest]
    public void BuildCommandResult_TruncatedStdout_ReportsFailureAndTruncation()
    {
        var stdout = BoundedProcessOutputBuffer.CreateWithoutTruncationMarker(32);
        var stderr = BoundedProcessOutputBuffer.CreateWithTruncationMarker(64);
        stdout.AppendLine(new string('x', 64));

        var result = BoundedProcessOutputBuffer.BuildCommandResult(0, stdout, stderr);

        result.Succeeded.Should().BeFalse();
        result.ExitCode.Should().NotBe(0);
        result.StandardOutput.Should().BeEmpty();
        result.StandardOutputTruncated.Should().BeTrue();
        result.StandardError.Should().Contain(BoundedProcessOutputBuffer.StdoutOverflowMessage);
    }

    [UnitTest]
    public void BuildCommandResult_FailedProcessWithTruncatedStdout_PreservesExitCodeAndFlag()
    {
        var stdout = BoundedProcessOutputBuffer.CreateWithoutTruncationMarker(32);
        var stderr = BoundedProcessOutputBuffer.CreateWithTruncationMarker(64);
        stdout.AppendLine(new string('x', 64));
        stderr.AppendLine("command failed");

        var result = BoundedProcessOutputBuffer.BuildCommandResult(137, stdout, stderr);

        result.ExitCode.Should().Be(137);
        result.StandardOutputTruncated.Should().BeTrue();
        result.StandardError.Should().Contain("command failed");
    }

    [UnitTest]
    public async Task Capture_LongUnterminatedOutput_DeliversBoundedChunksAndDrainsToExit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                ArgumentList = { "-c", "head -c 131072 /dev/zero | tr '\\0' x" }
            }
        };
        var stdout = BoundedProcessOutputBuffer.CreateWithoutTruncationMarker(64);
        var largestChunk = 0;
        process.Start();
        var outputReader = process.StandardOutput;
        var errorReader = process.StandardError;
        await using (var capture = new SubprocessOutputCapture(process, chunk =>
        {
            largestChunk = Math.Max(largestChunk, chunk.Length);
            stdout.AppendText(chunk);
        }, _ => { }))
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await capture.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Action readClosedOutput = () => outputReader.Peek();
        Action readClosedError = () => errorReader.Peek();
        readClosedOutput.Should().Throw<ObjectDisposedException>();
        readClosedError.Should().Throw<ObjectDisposedException>();

        largestChunk.Should().BeInRange(1, 4096);
        stdout.Length.Should().Be(64);
        stdout.IsTruncated.Should().BeTrue();
        process.ExitCode.Should().Be(0);
    }

}
