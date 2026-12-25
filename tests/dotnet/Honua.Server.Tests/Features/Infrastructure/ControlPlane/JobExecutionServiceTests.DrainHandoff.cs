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
    private const string HandoffRevision = "rc.3";

    [UnitTest]
    public async Task ProcessJob_HandedBackJobMeetsPartitionLeaseContention_KeepsTheHandoffRevision()
    {
        var durable = CreatePartitionLeasedProvisioningJob() with { DrainHandoffRevision = HandoffRevision };
        var store = CreateStatefulJobStore(() => durable, updated => durable = updated);
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance)
        {
            DeploymentRevision = HandoffRevision
        };

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        Assert.Equal(ExecutionJobStatus.Queued, durable.Status);
        Assert.Equal(HandoffRevision, durable.DrainHandoffRevision);
        await executor.DidNotReceive().ExecuteAsync(Arg.Any<ExecutionJobRecord>(),
            Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ClaimLoop_TaskOfASupersededDeployment_ClaimsNothing()
    {
        var deployment = Substitute.For<ITaskDeploymentProbe>();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deployment.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            polled.TrySetResult();
            return TaskDeploymentState.Superseded;
        });
        var queue = Substitute.For<IJobQueue>();
        queue.TryClaimAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            polled.TrySetResult();
            return (string?)null;
        });
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(queue, Substitute.For<IExecutionJobStore>(), [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance)
        {
            DeploymentProbe = deployment
        };

        await service.StartAsync(CancellationToken.None);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        await queue.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, default!, default!, default);
    }

    private static IExecutionJobStore CreateStatefulJobStore(
        Func<ExecutionJobRecord> read, Action<ExecutionJobRecord> write)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => read());
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { write(call.Arg<ExecutionJobRecord>()); return true; });
        return store;
    }
}
