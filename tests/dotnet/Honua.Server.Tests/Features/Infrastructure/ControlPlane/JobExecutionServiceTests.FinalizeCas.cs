// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public async Task ProcessJob_NonLeasedJobWithFinalizeCasExhaustion_DoesNotAbandonAsPartitionLeaseLost()
    {
        var (store, getCurrent) = CreateFinalizeCasConflictStore(
            CreateProvisioningJob() with { AttemptCount = 1, RetryPolicy = new JobRetryPolicy { MaxAttempts = 1 } });
        var queue = Substitute.For<IJobQueue>();
        using var service = new JobExecutionService(
            queue,
            store,
            [CreateSucceedingExecutor()],
            new ExecutionJobCancellationTokens(),
            [],
            null,
            NullLogger<JobExecutionService>.Instance);

        var initial = getCurrent();
        await InvokeProcessJobAsync(service, initial.OperationId, initial.ClaimedBy!);

        var final = getCurrent();
        Assert.Equal(ExecutionJobStatus.Queued, final.Status);
        Assert.Equal("Requeued: Finalization conflicted with concurrent job updates.", final.CurrentPhase);
        await store.DidNotReceive().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.CurrentPhase != null &&
                job.CurrentPhase.Contains("partition lease", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
        await queue.Received(1).RequeueAsync(
            initial.OperationId,
            Arg.Any<OperationPriority>(),
            null,
            Arg.Any<CancellationToken>());
    }

    private static (IExecutionJobStore Store, Func<ExecutionJobRecord> GetCurrent) CreateFinalizeCasConflictStore(
        ExecutionJobRecord initial)
    {
        var current = initial;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(initial.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => current);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var candidate = call.Arg<ExecutionJobRecord>();
                var succeeded = candidate.Status != ExecutionJobStatus.Succeeded;
                current = (succeeded ? candidate : current) with { Version = current.Version + 1 };
                return succeeded;
            });
        return (store, () => current);
    }
}
