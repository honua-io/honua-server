// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class VersionJobRunnerPersistenceTests
{
    [UnitTest]
    public async Task StartPostAsync_CompletionSaveFails_RetriesSuccessWithoutReplayingPost()
    {
        var manager = Substitute.For<IVersionManager>();
        manager.PostAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VersionPostResult(true, 3, 1, false));
        var invalidator = Substitute.For<IQueryResponseCacheInvalidator>();
        var completion = new TaskCompletionSource<VersionJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IVersionJobStore>();
        FailFirstCompletionSave(store, completion);
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(store);
        services.AddSingleton(invalidator);
        await using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(provider.GetRequiredService<IServiceScopeFactory>(), store,
            NullLogger<VersionJobRunner>.Instance);

        var started = await runner.StartPostAsync("svc", Guid.NewGuid());
        var completed = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

        completed.JobId.Should().Be(started.JobId);
        completed.Status.Should().Be(VersionJobStatus.Succeeded);
        completed.AppliedChanges.Should().Be(3);
        await manager.Received(1).PostAsync(started.VersionId, Arg.Any<CancellationToken>());
        await invalidator.Received(1).InvalidateQueryResponsesAsync(Arg.Any<CancellationToken>());
        await store.DidNotReceive().SaveAsync(
            Arg.Is<VersionJob>(job => job.Status == VersionJobStatus.Failed), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task StartPostAsync_PostedLayers_InvalidatesEditedLayerCachesForEachPostedLayer()
    {
        var manager = Substitute.For<IVersionManager>();
        manager.PostAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VersionPostResult(true, 2, 10, false) { PostedLayerIds = [7, 9, 7] });
        var editedInvalidator = Substitute.For<IEditedLayerCacheInvalidator>();
        var queryInvalidator = Substitute.For<IQueryResponseCacheInvalidator>();
        var store = Substitute.For<IVersionJobStore>();
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(store);
        services.AddSingleton(editedInvalidator);
        services.AddSingleton(queryInvalidator);
        await using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(provider.GetRequiredService<IServiceScopeFactory>(), store,
            NullLogger<VersionJobRunner>.Instance);

        await runner.StartPostAsync("svc", Guid.NewGuid());
        await runner.WaitForInFlightJobsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await editedInvalidator.Received(1).InvalidateEditedStorageLayerAsync(7, Arg.Any<CancellationToken>());
        await editedInvalidator.Received(1).InvalidateEditedStorageLayerAsync(9, Arg.Any<CancellationToken>());
        await queryInvalidator.Received(1).InvalidateQueryResponsesAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task StartPostAsync_PersistentTerminalSaveFailure_StopsAfterRetryCap()
    {
        var manager = Substitute.For<IVersionManager>();
        manager.PostAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VersionPostResult(true, 1, 1, false));
        var store = Substitute.For<IVersionJobStore>();
        var terminalAttempts = 0;
        store.SaveAsync(Arg.Any<VersionJob>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var job = call.Arg<VersionJob>();
            if (job.Status is VersionJobStatus.Pending or VersionJobStatus.Running)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref terminalAttempts);
            return Task.FromException(new InvalidOperationException("Persistent outage"));
        });

        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(store);
        await using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(new VersionJobRunnerOptions
        {
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>(),
            JobStore = store,
            Logger = NullLogger<VersionJobRunner>.Instance,
            MaxTerminalSaveAttempts = 3,
            InitialTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(5),
            MaxTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(20)
        });

        await runner.StartPostAsync("svc", Guid.NewGuid());
        await runner.WaitForInFlightJobsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        terminalAttempts.Should().Be(3);
    }

    [UnitTest]
    public async Task StartPostAsync_NonTransientTerminalSaveFailure_AbandonsOnFirstAttempt()
    {
        var manager = Substitute.For<IVersionManager>();
        manager.PostAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VersionPostResult(true, 1, 1, false));
        var store = Substitute.For<IVersionJobStore>();
        var terminalAttempts = 0;
        store.SaveAsync(Arg.Any<VersionJob>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var job = call.Arg<VersionJob>();
            if (job.Status is VersionJobStatus.Pending or VersionJobStatus.Running)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref terminalAttempts);
            return Task.FromException(new ArgumentException("Schema constraint violated"));
        });

        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(store);
        await using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(new VersionJobRunnerOptions
        {
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>(),
            JobStore = store,
            Logger = NullLogger<VersionJobRunner>.Instance,
            MaxTerminalSaveAttempts = 5,
            InitialTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(50),
            MaxTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(100)
        });

        await runner.StartPostAsync("svc", Guid.NewGuid());
        await runner.WaitForInFlightJobsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        terminalAttempts.Should().Be(1);
    }

    [UnitTest]
    public void VersionJobRunner_ImplementsHostedServiceForShutdownDrain()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IVersionJobStore>(),
            NullLogger<VersionJobRunner>.Instance);

        runner.Should().BeAssignableTo<IHostedService>();
    }

    [UnitTest]
    public async Task StartPostAsync_WhenHostStoppingDuringTransientSaveFailure_StillRetriesTerminalSave()
    {
        using var stoppingCts = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stoppingCts.Token);
        var manager = Substitute.For<IVersionManager>();
        manager.PostAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stoppingCts.Cancel();
            return Task.FromResult(new VersionPostResult(true, 1, 1, false));
        });
        var completion = new TaskCompletionSource<VersionJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IVersionJobStore>();
        FailFirstCompletionSave(store, completion);
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(store);
        await using var provider = services.BuildServiceProvider();
        var runner = new VersionJobRunner(new VersionJobRunnerOptions
        {
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>(),
            JobStore = store,
            Logger = NullLogger<VersionJobRunner>.Instance,
            Lifetime = lifetime,
            MaxTerminalSaveAttempts = 3,
            InitialTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(5),
            MaxTerminalSaveRetryDelay = TimeSpan.FromMilliseconds(20)
        });

        await runner.StartPostAsync("svc", Guid.NewGuid());
        await runner.WaitForInFlightJobsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        completion.Task.IsCompletedSuccessfully.Should().BeTrue();
        (await completion.Task).Status.Should().Be(VersionJobStatus.Succeeded);
    }

    private static void FailFirstCompletionSave(
        IVersionJobStore store, TaskCompletionSource<VersionJob> completion)
    {
        var terminalAttempts = 0;
        store.SaveAsync(Arg.Any<VersionJob>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var job = call.Arg<VersionJob>();
            if (job.Status is VersionJobStatus.Pending or VersionJobStatus.Running)
            {
                return Task.CompletedTask;
            }

            if (Interlocked.Increment(ref terminalAttempts) == 1)
            {
                return Task.FromException(new InvalidOperationException("Store unavailable"));
            }

            completion.TrySetResult(job);
            return Task.CompletedTask;
        });
    }
}
