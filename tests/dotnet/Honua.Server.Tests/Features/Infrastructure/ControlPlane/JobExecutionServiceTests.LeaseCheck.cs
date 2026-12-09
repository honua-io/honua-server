// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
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

    private static JobExecutionContext LeaseCheckContext(ExecutionJobRecord storedJob, string workerId)
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync(storedJob.OperationId, Arg.Any<CancellationToken>()).Returns(storedJob);
        return new JobExecutionContext(
            storedJob.OperationId, workerId, jobStore, null, JobHeartbeatPolicy.Default, null, NullLogger.Instance);
    }
}
