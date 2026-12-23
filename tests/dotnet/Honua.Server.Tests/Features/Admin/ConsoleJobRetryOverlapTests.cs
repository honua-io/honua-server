// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class ConsoleJobRetryOverlapTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public Task RetryAsync_AnotherRetryStartsWhileACancelledOneIsUndone_ProgressStaysOpenForTheAcceptedRetry()
        => RetryWhileACancelledRetryIsUndoneAsync(_ => Task.CompletedTask);

    [IntegrationTest]
    public Task RetryAsync_HoldIsLostWhileACancelledRetryIsUndone_ProgressStaysOpenForTheAcceptedRetry()
        => RetryWhileACancelledRetryIsUndoneAsync(harness => harness.ExecuteAsync($"DELETE FROM {harness.Table("leases")}"));

    private async Task RetryWhileACancelledRetryIsUndoneAsync(Func<ControlPlaneStateHarness, Task> beforeSecondRetry)
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(ConsoleJobRetryOverlapTests));
        var job = ConsoleJobRetryGuardTests.CustomCodeJob([]);
        await harness.CreateJobStore().SetAsync(job);
        await harness.CreateProgressStore().SetProgressAsync(
            job.OperationId, ConsoleJobRetryGuardTests.FailedAttemptProgress(job.OperationId));
        var undoing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeUndo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var firstServer = Server(harness, CancelledBeforeAdmission(harness.CreateJobStore(), async () =>
        {
            undoing.SetResult();
            await resumeUndo.Task;
        }));
        await using var secondServer = Server(harness, harness.CreateJobStore());

        var cancelled = RetryAsync(firstServer, job.OperationId);
        await undoing.Task;
        await beforeSecondRetry(harness);
        var accepted = RetryAsync(secondServer, job.OperationId);
        // A retry that has to wait for the first one does not finish here.
        await ((Task)accepted).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        resumeUndo.SetResult();

        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        (await accepted).Should().NotBeNull();
        (await harness.CreateJobStore().GetAsync(job.OperationId))!.Status.Should().Be(ExecutionJobStatus.Queued);
        (await harness.CreateProgressStore().GetProgressAsync<GeoprocessingProgress>(job.OperationId))!
            .WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
    }

    private static Task<ConsoleJobControlResponse?> RetryAsync(IServiceProvider server, string jobId)
        => ConsoleJobRetryGuardTests.CreateConsole(server).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

    // The request ends at admission. The pause follows the read that decides whether to restore the earlier progress.
    private static IExecutionJobStore CancelledBeforeAdmission(PostgresExecutionJobStore stored, Func<Task> pause)
    {
        var store = Substitute.For<IExecutionJobStore>();
        var cancelled = false;
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ =>
            {
                cancelled = true;
                throw new OperationCanceledException();
            });
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var record = await stored.GetAsync(call.Arg<string>());
            if (cancelled)
            {
                await pause();
            }

            return record;
        });
        return store;
    }

    private static ServiceProvider Server(ControlPlaneStateHarness harness, IExecutionJobStore store)
        => new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton<IUniversalProgressStore>(harness.CreateProgressStore())
            .AddSingleton(harness.Leases)
            .BuildServiceProvider();
}
