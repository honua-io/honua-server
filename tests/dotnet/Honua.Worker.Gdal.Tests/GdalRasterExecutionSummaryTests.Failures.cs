// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class GdalRasterExecutionSummaryTests
{
    [UnitTheory]
    [InlineData("echo 'ERROR 1: write failed: No space left on device' >&2; exit 1", RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted")]
    [InlineData("echo 'ERROR 1: Free disk space available is 4096 bytes, whereas 1073741824 are at least necessary.' >&2; exit 1", RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted")]
    [InlineData("echo 'ERROR 11: HTTP response code: 503' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 15: InvalidCredentials: No valid credentials found' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 1: CURL error: Could not resolve host' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 2: Out of memory allocating 9 bytes' >&2; exit 1", RasterTelemetryFailureClass.MemoryCapacity, "memory-exhausted")]
    [InlineData("kill -9 $$", RasterTelemetryFailureClass.MemoryCapacity, "tool-killed")]
    [InlineData("echo 'ERROR 6: unsupported' >&2; exit 1", RasterTelemetryFailureClass.Algorithm, "tool-failed")]
    public async Task FailedTool_IsClassifiedByWhatStoppedIt(
        string script, RasterTelemetryFailureClass expectedClass, string expectedReason)
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), (_, _, cancellationToken) =>
            RunShellAsync(_scratch, script, cancellationToken));

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        summary.FailureClass.Should().Be(expectedClass);
        summary.ReasonCode.Should().Be(expectedReason);
    }

    [UnitTest]
    public async Task ToolPastItsTimeLimit_IsATimeLimitFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
            try
            {
                return await RunShellAsync(_scratch, "sleep 20", timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return JobExecutionResult.Failed("sh timed out.");
            }
        });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.TimedOut);
        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.TimeLimit);
        summary.ReasonCode.Should().Be("tool-time-limit");
    }

    [UnitTest]
    public async Task ToolFailureTheExecutorRecoveredFrom_IsNotAFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            await RunShellAsync(_scratch, "exit 1", cancellationToken);
            return JobExecutionResult.Succeeded();
        });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Succeeded);
        summary.FailureClass.Should().BeNull();
    }

    [UnitTest]
    public async Task RejectedInput_IsAnInputFailure()
    {
        var summary = await RunAsync(
            GdalJobFactory.Job(ProcessId),
            (_, _, _) => Task.FromResult(JobExecutionResult.InvalidInput("bad cell size")));

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Input);
        summary.ReasonCode.Should().Be("input-invalid");
    }

    [UnitTest]
    public async Task FullScratchDuringPublication_IsAScratchFailure()
    {
        const int noSpaceLeft = 28;
        var act = () => RunAsync(
            GdalJobFactory.Job(ProcessId),
            (_, _, _) => throw new IOException("No space left on device", noSpaceLeft));

        var summary = await RunFailingAsync<IOException>(act);

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.ScratchCapacity);
    }

    [UnitTest]
    public async Task ArtifactStoreFault_IsAStorageFailureWithAFailedRequest()
    {
        var brokenStore = Substitute.For<IGeoprocessingOutputObjectStore>();
        brokenStore.StoreReference.Returns("gp-outputs");
        brokenStore.WriteAsync(default!, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new HttpRequestException("https://private-bucket.example/secret-key"));

        var summary = await RunFailingAsync<HttpRequestException>(
            () => RunAsync(GdalJobFactory.Job(ProcessId), PublishOutputAsync, brokenStore));

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.ArtifactStorage);
        summary.ReasonCode.Should().Be("artifact-store-failed");
        summary.Actual.ArtifactWriteRequestCount.Should().Be(1);
        summary.Actual.ArtifactWriteFailureCount.Should().Be(1);
        RasterExecutionTelemetryJson.Serialize(summary).Should().NotContain("private-bucket").And.NotContain("secret-key");
    }

    [UnitTest]
    public async Task JobPastItsTimeLimit_IsATimeLimitFailure()
    {
        var summary = await RunInterruptedAsync(context => context.JobTimeLimitReached = true);

        summary.Outcome.Should().Be(RasterTelemetryOutcome.TimedOut);
        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.TimeLimit);
        summary.ReasonCode.Should().Be("job-time-limit");
    }

    [UnitTest]
    public async Task JobStoppedWithTimeLeft_IsCancelledAndNotAFailure()
    {
        var summary = await RunInterruptedAsync(_ => { });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Cancelled);
        summary.FailureClass.Should().BeNull();
        summary.ReasonCode.Should().Be("interrupted");
    }

    [UnitTest]
    public async Task OutputTheJobNoLongerAccepts_IsNotASuccess()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), (job, context, cancellationToken) =>
        {
            _context.RejectsArtifacts = true;
            return PublishOutputAsync(job, context, cancellationToken);
        });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Cancelled);
        summary.Actual.OutputBytes.Should().BeNull("the output was never registered");
    }

    [UnitTest]
    public async Task ForgottenToolFailure_DoesNotExplainALaterFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            await RunShellAsync(_scratch, "kill -9 $$", cancellationToken);
            RasterExecutionRecorder.Current!.ForgetToolFailure();
            return JobExecutionResult.InvalidInput("metadata is too large");
        });

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Input);
    }

    [UnitTest]
    public async Task ToolFailureFollowedByAWorkingTool_DoesNotExplainALaterFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            await RunShellAsync(_scratch, "kill -9 $$", cancellationToken);
            await RunShellAsync(_scratch, "true", cancellationToken);
            return JobExecutionResult.Failed("result is too large");
        });

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Other);
    }

    [UnitTest]
    public async Task MalformedStoredSource_KeepsTheExecutorsOwnResult()
    {
        var job = JobWithStagedSource(sourceLength: 16);
        var key = GdalWorkerParameterKeys.StepRasterSourcePrefix + "source";
        var descriptor = JsonNode.Parse(job.Spec.Parameters[key])!;
        descriptor["content"] = null;
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal) { [key] = descriptor.ToJsonString() };
        _context = new RecordingJobExecutionContext(job.OperationId);

        var result = await CreateDispatcher(Succeed, _store).ExecuteAsync(
            job with { Spec = job.Spec with { Parameters = parameters } }, _context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        _context.RasterExecutions.Should().ContainSingle().Which.Outcome.Should().Be(RasterTelemetryOutcome.Refused);
    }

    [UnitTest]
    public async Task UnavailableStagedSource_IsAStorageFailure()
    {
        var job = JobWithStagedSource(sourceLength: 16);
        _store.Objects.Clear();

        var summary = await RunAsync(job, Succeed);

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.ArtifactStorage);
    }

    private async Task<RasterExecutionTelemetrySummary> RunInterruptedAsync(Action<RecordingJobExecutionContext> whenInterrupted)
    {
        using var interruption = new CancellationTokenSource();
        var job = GdalJobFactory.Job(ProcessId);
        _context = new RecordingJobExecutionContext(job.OperationId);
        var dispatcher = CreateDispatcher(async (_, _, cancellationToken) =>
        {
            whenInterrupted(_context);
            await interruption.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return JobExecutionResult.Succeeded();
        }, _store);

        var act = () => dispatcher.ExecuteAsync(job, _context, interruption.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        return _context.RasterExecutions.Should().ContainSingle().Subject;
    }
}
