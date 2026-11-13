// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Collection("Unit")]
public sealed class MigrationBatchBackgroundServiceTests
{
    [UnitTest]
    public async Task AdvanceActiveBatches_WhenCatalogNotRegistered_NoOpsInsteadOfThrowing()
    {
        // No IMigrationBatchRunCatalog / IMigrationBatchOrchestrator registered,
        // mirroring a host where the infrastructure composition root was skipped.
        using var provider = new ServiceCollection().BuildServiceProvider();
        var leaderElection = Substitute.For<IDistributedLeaderElection>();
        leaderElection.InstanceId.Returns("test-instance");

        var service = new MigrationBatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new MigrationBatchLeadership(leaderElection),
            NullLogger<MigrationBatchBackgroundService>.Instance);

        await InvokeAdvanceActiveBatchesAsync(service);
    }

    [UnitTest]
    public async Task BatchLeadership_WhileAdvancing_RenewsTheLease()
    {
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var election = Substitute.For<IDistributedLeaderElection>();
        election.HeartbeatAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            heartbeat.TrySetResult();
            return Task.FromResult(true);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await new MigrationBatchLeadership(election).RunWhileLeaderAsync(
            token => heartbeat.Task.WaitAsync(token), timeout.Token);
        await election.Received().HeartbeatAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task BatchLeadership_WhenLeaseIsLost_CancelsAdvancement()
    {
        var election = Substitute.For<IDistributedLeaderElection>();
        election.HeartbeatAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var work = new MigrationBatchLeadership(election).RunWhileLeaderAsync(
            token => Task.Delay(Timeout.InfiniteTimeSpan, token), timeout.Token);
        await FluentActions.Awaiting(() => work).Should().ThrowAsync<OperationCanceledException>();
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task BatchLeadership_WhenRenewalFails_CancelsAdvancementAndSurfacesFailure()
    {
        var election = Substitute.For<IDistributedLeaderElection>();
        election.HeartbeatAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("lease unavailable")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var work = new MigrationBatchLeadership(election).RunWhileLeaderAsync(
            token => Task.Delay(Timeout.InfiniteTimeSpan, token), timeout.Token);
        await FluentActions.Awaiting(() => work).Should().ThrowAsync<InvalidOperationException>();
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task BatchLeadership_WhenLeaseProviderCancels_CancelsAdvancement()
    {
        var election = Substitute.For<IDistributedLeaderElection>();
        election.HeartbeatAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new OperationCanceledException("lease provider timeout")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var work = new MigrationBatchLeadership(election).RunWhileLeaderAsync(
            token => Task.Delay(Timeout.InfiniteTimeSpan, token), timeout.Token);
        await FluentActions.Awaiting(() => work).Should().ThrowAsync<OperationCanceledException>();
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task BatchLeadership_WhenAdvancementCompletes_DoesNotCancelInFlightRenewal()
    {
        var renewalStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRenewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var election = Substitute.For<IDistributedLeaderElection>();
        election.HeartbeatAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.Arg<CancellationToken>();
            renewalStarted.TrySetResult(token);
            return await finishRenewal.Task.WaitAsync(token);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var work = new MigrationBatchLeadership(election).RunWhileLeaderAsync(
            token => renewalStarted.Task.WaitAsync(token), timeout.Token);
        var renewalToken = await renewalStarted.Task.WaitAsync(timeout.Token);
        try
        {
            await Task.WhenAny(work, Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token));
            renewalToken.IsCancellationRequested.Should().BeFalse("batch completion must not interrupt shared leadership renewal");
        }
        finally
        {
            finishRenewal.TrySetResult(true);
            await work;
        }
    }

    private static async Task InvokeAdvanceActiveBatchesAsync(MigrationBatchBackgroundService service)
    {
        var method = typeof(MigrationBatchBackgroundService).GetMethod(
            "AdvanceActiveBatchesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull("the advance loop body should exist");

        try
        {
            await (Task)method!.Invoke(service, new object[] { CancellationToken.None })!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Surface the real failure (e.g. the unregistered-service error this
            // guard prevents) rather than the reflection wrapper.
            throw ex.InnerException;
        }
    }
}
