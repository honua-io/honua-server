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
        var current = CreateProvisioningJob();
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(current.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => current);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var candidate = call.Arg<ExecutionJobRecord>();
                if (candidate.Status == ExecutionJobStatus.Running)
                {
                    current = candidate with { Version = current.Version + 1 };
                    return true;
                }

                if (candidate.Status == ExecutionJobStatus.Succeeded)
                {
                    current = current with { Version = current.Version + 1 };
                    return false;
                }

                current = candidate with { Version = current.Version + 1 };
                return true;
            });
        var queue = Substitute.For<IJobQueue>();
        using var service = new JobExecutionService(
            queue,
            store,
            [CreateSucceedingExecutor()],
            new ExecutionJobCancellationTokens(),
            [],
            null,
            NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, current.OperationId, current.ClaimedBy!);

        await store.DidNotReceive().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job => job.Status == ExecutionJobStatus.Queued),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
        await queue.DidNotReceive().RequeueAsync(
            current.OperationId,
            Arg.Any<OperationPriority>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }
}
