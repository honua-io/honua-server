// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public async Task ThrowIfExecutionLeaseLost_OwnedJobWithOperatorCancellation_ThrowsOperationCanceled()
    {
        var running = CreateProvisioningJob() with
        {
            Status = ExecutionJobStatus.Running,
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        using var context = LeaseCheckContext(running, running.ClaimedBy!);

        await Assert.ThrowsAsync<OperationCanceledException>(() => context.ThrowIfExecutionLeaseLostAsync());
        Assert.False(context.LeaseLost);
    }

    [UnitTest]
    public async Task ThrowIfExecutionLeaseLost_JobClaimedByAnotherWorker_ThrowsLeaseLost()
    {
        var reclaimed = CreateProvisioningJob(claimedBy: "worker-new") with { Status = ExecutionJobStatus.Running };
        using var context = LeaseCheckContext(reclaimed, "worker-stale");

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.ThrowIfExecutionLeaseLostAsync());
        Assert.True(context.LeaseLost);
    }

    [UnitTest]
    public async Task RecordRasterExecution_StoresTheSummaryOnlyForTheWorkerThatHoldsTheJob()
    {
        var running = CreateProvisioningJob(claimedBy: "worker-new") with { Status = ExecutionJobStatus.Running };
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync(running.OperationId, Arg.Any<CancellationToken>()).Returns(running);
        var stored = new List<ExecutionJobRecord>();
        jobStore.TrySetAsync(Arg.Do<ExecutionJobRecord>(stored.Add), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(true);
        using var stale = new JobExecutionContext(
            running.OperationId, "worker-stale", jobStore, null, JobHeartbeatPolicy.Default, null, NullLogger.Instance);
        using var earlierAttempt = new JobExecutionContext(
            running.OperationId, "worker-new", jobStore, null, JobHeartbeatPolicy.Default, null, NullLogger.Instance,
            running.AttemptCount + 1);
        using var owner = new JobExecutionContext(
            running.OperationId, "worker-new", jobStore, null, JobHeartbeatPolicy.Default, null, NullLogger.Instance);

        await stale.RecordRasterExecutionAsync(RasterExecution());
        await earlierAttempt.RecordRasterExecutionAsync(RasterExecution());
        Assert.Empty(stored);
        Assert.True(stale.LeaseLost);
        Assert.True(earlierAttempt.LeaseLost);

        await owner.RecordRasterExecutionAsync(RasterExecution());
        Assert.Equal("ok", RasterExecutionTelemetryJson.Deserialize(Assert.Single(stored).RasterExecutionJson!).ReasonCode);
    }

    private static RasterExecutionTelemetrySummary RasterExecution() => new()
    {
        Placement = RasterExecutionPlacement.Local,
        BackendFamily = RasterTelemetryBackendFamily.LocalNative,
        WorkerVersion = "1.0.0",
        InputResidencies = [RasterInputResidency.Unknown],
        Admission = RasterTelemetryAdmissionClass.Accepted,
        Outcome = RasterTelemetryOutcome.Succeeded,
        ReasonCode = "ok",
        Estimate = new RasterExecutionEstimateSummary { SourceCount = 0, UsesMeasuredInput = false },
        Actual = new RasterExecutionActualSummary(),
    };

    private static JobExecutionContext LeaseCheckContext(ExecutionJobRecord storedJob, string workerId)
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync(storedJob.OperationId, Arg.Any<CancellationToken>()).Returns(storedJob);
        return new JobExecutionContext(
            storedJob.OperationId, workerId, jobStore, null, JobHeartbeatPolicy.Default, null, NullLogger.Instance);
    }
}
