// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Tiles;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public async Task ProcessJob_InvalidContractVersion_FailsCleanlyWithoutRunningExecutor()
    {
        var baseJob = CreateProvisioningJob();
        var durable = baseJob with
        {
            Spec = baseJob.Spec with { ContractVersion = 0 }
        };
        var store = CreateStatefulJobStore(() => durable, updated => durable = updated);
        var queue = Substitute.For<IJobQueue>();
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(queue, store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        Assert.Equal(ExecutionJobStatus.Failed, durable.Status);
        Assert.Contains("contract version", durable.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await executor.DidNotReceive().ExecuteAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<IJobExecutionContext>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ProcessJob_NewerContractVersion_RequeuesForCompatibleWorkerWithoutRunningExecutor()
    {
        var baseJob = CreateProvisioningJob();
        var durable = baseJob with
        {
            Spec = baseJob.Spec with { ContractVersion = ExecutionWorkerLaunch.MaxSupportedContractVersion + 1 }
        };
        var store = CreateStatefulJobStore(() => durable, updated => durable = updated);
        var queue = Substitute.For<IJobQueue>();
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(queue, store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        Assert.Equal(ExecutionJobStatus.Queued, durable.Status);
        Assert.Null(durable.ClaimedBy);
        await executor.DidNotReceive().ExecuteAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<IJobExecutionContext>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("tile-export", TileExportExecutionSpecBuilder.ContractVersion)]
    [InlineData("typed-raster-source", RasterSourceContract.JobContractVersion)]
    [InlineData("custom-code", CustomCodeJobContract.ContractVersion)]
    public async Task ProcessJob_ContractVersionThisServerSubmits_RunsTheExecutor(string workloadName, int contractVersion)
    {
        var baseJob = CreateProvisioningJob();
        var durable = baseJob with
        {
            Spec = baseJob.Spec with { WorkloadName = workloadName, ContractVersion = contractVersion }
        };
        var store = CreateStatefulJobStore(() => durable, updated => durable = updated);
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        await executor.Received(1).ExecuteAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<IJobExecutionContext>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ProcessJob_MidJobShutdownDuringRollback_ReleasesPartitionLeaseAndRequeuesIdempotently()
    {
        var durable = CreatePartitionLeasedProvisioningJob();
        var store = CreateStatefulJobStore(() => durable, updated => durable = updated);
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var releasedLease = false;
        store.ReleaseLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                releasedLease = true;
                return Task.CompletedTask;
            });
        var queue = Substitute.For<IJobQueue>();
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        using var stopping = new CancellationTokenSource();
        executor.ExecuteAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await stopping.CancelAsync();
                throw new OperationCanceledException(call.Arg<CancellationToken>());
            });
        using var service = new JobExecutionService(queue, store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!, stopping.Token);

        Assert.True(releasedLease);
        Assert.Equal(ExecutionJobStatus.Queued, durable.Status);
        Assert.Null(durable.ClaimedBy);
        Assert.Empty(durable.CommittedEffectReferences);
    }
}
