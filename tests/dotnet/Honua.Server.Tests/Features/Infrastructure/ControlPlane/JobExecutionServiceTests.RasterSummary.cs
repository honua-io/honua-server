// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public async Task ProcessJob_RasterJobCancelledBeforeStart_ReportsSubmittedSummaryAsCancelled()
    {
        var executor = RasterExecutor(JobExecutionResult.Succeeded());

        var settled = await ProcessSubmittedRasterJobAsync(
            executor, job => job with { CancellationRequestedAt = DateTimeOffset.UtcNow });

        settled.Status.Should().Be(ExecutionJobStatus.Cancelled);
        ExecutionJobReconcilerTests.AssertSettledSummary(settled, RasterTelemetryOutcome.Cancelled);
        await executor.DidNotReceive().ExecuteAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ProcessJob_RasterJobSucceedsWithoutWorkerSummary_ReportsSubmittedSummaryAsSucceeded()
    {
        var settled = await ProcessSubmittedRasterJobAsync(RasterExecutor(JobExecutionResult.Succeeded()), job => job);

        settled.Status.Should().Be(ExecutionJobStatus.Succeeded);
        ExecutionJobReconcilerTests.AssertSettledSummary(settled, RasterTelemetryOutcome.Succeeded);
    }

    [UnitTest]
    public async Task ProcessJob_RasterJobThrowsOnLastAttempt_ReportsSubmittedSummaryAsFailed()
    {
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        executor.ExecuteAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<JobExecutionResult>>(_ => throw new InvalidOperationException("unexpected"));

        var settled = await ProcessSubmittedRasterJobAsync(
            executor, job => job with { RetryPolicy = new JobRetryPolicy { MaxAttempts = 1, BaseDelay = TimeSpan.Zero } });

        settled.Status.Should().Be(ExecutionJobStatus.Failed);
        ExecutionJobReconcilerTests.AssertSettledSummary(settled, RasterTelemetryOutcome.Failed);
    }

    private static IJobExecutor RasterExecutor(JobExecutionResult result)
    {
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        executor.ExecuteAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(result);
        return executor;
    }

    private static async Task<ExecutionJobRecord> ProcessSubmittedRasterJobAsync(
        IJobExecutor executor, Func<ExecutionJobRecord, ExecutionJobRecord> arrange)
    {
        var current = arrange(CreateProvisioningJob() with
        {
            RasterExecutionJson = ExecutionJobReconcilerTests.CreateSubmittedServerRasterSummaryJson(),
        });
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(current.OperationId, Arg.Any<CancellationToken>()).Returns(_ => current);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                current = call.Arg<ExecutionJobRecord>();
                return true;
            });
        using var service = new JobExecutionService(
            Substitute.For<IJobQueue>(), store, [executor], new ExecutionJobCancellationTokens(), [],
            Substitute.For<IExecutionLogStore>(), NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, current.OperationId, current.ClaimedBy!);

        return current;
    }
}
