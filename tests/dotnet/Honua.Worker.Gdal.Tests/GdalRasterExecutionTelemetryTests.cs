// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterExecutionTelemetryTests
{
    [UnitTest]
    public async Task Dispatch_Succeeded_EmitsVersionedTelemetrySummaryWithoutSecrets()
    {
        var executor = CreateExecutor(JobExecutionResult.Succeeded());
        var context = new RecordingJobExecutionContext("op-secret-job-id");
        var job = CreateJob("raster.test.echo", "tenant-secret");

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        var summary = ReadSingleSummary(context, ExecutionLogLevel.Info);
        summary.Version.Should().Be(RasterExecutionTelemetry.CurrentVersion);
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Succeeded);
        summary.Admission.Should().Be(RasterTelemetryAdmissionClass.Accepted);
        summary.ReasonCode.Should().Be("ok");
        summary.InputResidencies.Should().Equal(RasterInputResidency.Unknown);
        summary.Estimate.SourceCount.Should().Be(0);
        summary.Estimate.UsesConservativeValues.Should().BeTrue();
        summary.Actual.RunSeconds.Should().BeGreaterOrEqualTo(0.0);
        summary.Actual.PeakRssBytes.Should().BeNull();
        summary.Actual.PeakScratchBytes.Should().BeNull();
        summary.Batch.Should().BeNull();
        context.Logs[0].Metadata![GdalRasterExecutionTelemetry.LogMetadataKey]
            .Should().NotContain("op-secret-job-id")
            .And.NotContain("tenant-secret");
    }

    [UnitTest]
    public async Task Dispatch_Failed_EmitsWarningTelemetrySummary()
    {
        var executor = CreateExecutor(JobExecutionResult.Failed("secret-path=/tmp/data.tif"));
        var context = new RecordingJobExecutionContext("op-fail-1");
        var job = CreateJob("raster.test.echo", "tenant-1");

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        var summary = ReadSingleSummary(context, ExecutionLogLevel.Warning);
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        summary.ReasonCode.Should().Be("execution-failed");
        context.Logs[0].Metadata![GdalRasterExecutionTelemetry.LogMetadataKey]
            .Should().NotContain("secret-path");
    }

    [UnitTest]
    public void ResolvePlacement_MatchesStaticBatchEnvironment()
    {
        GdalRasterExecutionTelemetry.ResolvePlacement(null).Should().Be(RasterExecutionPlacement.Local);
        GdalRasterExecutionTelemetry.ResolvePlacement(" ").Should().Be(RasterExecutionPlacement.Local);
        GdalRasterExecutionTelemetry.ResolvePlacement("batch-job-1").Should().Be(RasterExecutionPlacement.Batch);
    }

    [UnitTest]
    public async Task Dispatch_WhenTelemetryEmitThrows_PreservesSucceededResult()
    {
        var executor = CreateExecutor(JobExecutionResult.Succeeded());
        var context = new FailingLogJobExecutionContext("op-log-fail");

        var result = await executor.ExecuteAsync(CreateJob("raster.test.echo", "tenant-1"), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task Dispatch_WhenTelemetryEmitThrows_PreservesOriginalHandlerException()
    {
        var executor = new GdalDispatchJobExecutor(
            [new ThrowingProcessExecutor("raster.test.echo", new InvalidOperationException("handler-boom"))],
            NullLogger<GdalDispatchJobExecutor>.Instance);
        var context = new FailingLogJobExecutionContext("op-log-fail");

        var act = () => executor.ExecuteAsync(CreateJob("raster.test.echo", "tenant-1"), context, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler-boom");
    }

    private static GdalDispatchJobExecutor CreateExecutor(JobExecutionResult result)
        => new([new StubProcessExecutor("raster.test.echo", result)], NullLogger<GdalDispatchJobExecutor>.Instance);

    private static ExecutionJobRecord CreateJob(string processId, string backend)
        => new()
        {
            OperationId = "op-secret-job-id",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = backend,
                WorkloadName = processId,
                RuntimeProfile = RuntimeProfiles.Native,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [GdalWorkerParameterKeys.ProcessDefinitions] = processId,
                },
            },
        };

    private static RasterExecutionTelemetrySummary ReadSingleSummary(
        RecordingJobExecutionContext context,
        ExecutionLogLevel expectedLevel)
    {
        context.Logs.Should().ContainSingle();
        var entry = context.Logs[0];
        entry.Level.Should().Be(expectedLevel);
        entry.Phase.Should().Be(RasterExecutionTelemetry.Activities.Run);
        entry.Metadata.Should().ContainKey(GdalRasterExecutionTelemetry.LogMetadataKey);
        return RasterExecutionTelemetryJson.Deserialize(entry.Metadata![GdalRasterExecutionTelemetry.LogMetadataKey]);
    }

    private sealed class StubProcessExecutor(string processId, JobExecutionResult result) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public IReadOnlySet<string> ProcessIds { get; } = new HashSet<string>(StringComparer.Ordinal) { processId };

        public Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    private sealed class ThrowingProcessExecutor(string processId, Exception exception) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public IReadOnlySet<string> ProcessIds { get; } = new HashSet<string>(StringComparer.Ordinal) { processId };

        public Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
            => Task.FromException<JobExecutionResult>(exception);
    }

    private sealed class FailingLogJobExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
            => Task.FromException(new IOException("log-store-down"));

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
