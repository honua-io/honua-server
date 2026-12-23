// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Import.TileCachePackage;
using Honua.Migration;
using Honua.Server.Features.Admin.Jobs;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ConsoleJobImportRetryGuardTests
{
    [UnitTest]
    public async Task RetryAsync_ImportProgressReopenThrows_AbortsAdmissionWithoutRequeueing()
    {
        const string jobId = "geoserver-reopen-failure-1";
        var job = ConsoleJobImportRetryTests.ImportJob(jobId, ExecutionJobKind.GeoServerImport, "{}");
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(jobId, Arg.Any<CancellationToken>()).Returns(job);
        var queue = Substitute.For<IJobQueue>();
        var progressStore = Substitute.For<IUniversalProgressStore>();
        progressStore.GetProgressAsync(jobId, Arg.Any<CancellationToken>())
            .Returns<Task<IOperationProgress?>>(_ => throw new InvalidOperationException("progress outage"));
        using var services = BuildServices(store, progressStore, s => s.AddSingleton(queue));

        var act = async () => await ConsoleJobRetryGuardTests.CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobServiceUnavailableException>();
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
        await queue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTest]
    public async Task RetryAsync_TilePackageStorageProbeThrows_ReportsUnavailableWithoutRequeueing()
    {
        const string jobId = "tpk-storage-outage-1";
        var job = ConsoleJobImportRetryTests.TilePackageJob(jobId, "staged-file-1");
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(jobId, Arg.Any<CancellationToken>()).Returns(job);
        var queue = Substitute.For<IJobQueue>();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.ExistsAsync("staged-file-1", Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new IOException("storage outage"));
        using var services = BuildServices(store, new UniversalProgressStore(), s => s.AddSingleton(queue).AddSingleton(storage));
        var console = ConsoleJobRetryGuardTests.CreateConsole(services);

        var actions = await console.GetActionsAsync(new DefaultHttpContext(), jobId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), jobId, null, null, CancellationToken.None);
        var act = async () => await console.RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        actions!.Actions.Single(a => a.Name == "retry").Allowed.Should().BeFalse();
        actions.Actions.Single(a => a.Name == "retry").DisabledReason.Should().Contain("storage is unavailable");
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        diagnostics.Attempt.Retry.DisabledReason.Should().Contain("storage is unavailable");
        await act.Should().ThrowAsync<ConsoleJobServiceUnavailableException>();
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
        await queue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTest]
    public async Task RetryAsync_GeoservicesProgressLookupThrows_ReportsUnavailableWithoutRequeueing()
    {
        const string jobId = "geoservices-progress-outage-1";
        var job = ConsoleJobImportRetryTests.ImportJob(jobId, ExecutionJobKind.GeoservicesImport, "{}");
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(jobId, Arg.Any<CancellationToken>()).Returns(job);
        var queue = Substitute.For<IJobQueue>();
        var progressStore = Substitute.For<IUniversalProgressStore>();
        progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId, Arg.Any<CancellationToken>())
            .Returns<Task<GeoservicesImportProgress?>>(_ => throw new InvalidOperationException("progress outage"));
        using var services = BuildServices(store, progressStore, s => s.AddSingleton(queue));
        var console = ConsoleJobRetryGuardTests.CreateConsole(services);

        var actions = await console.GetActionsAsync(new DefaultHttpContext(), jobId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), jobId, null, null, CancellationToken.None);
        var act = async () => await console.RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        actions!.Actions.Single(a => a.Name == "retry").Allowed.Should().BeFalse();
        actions.Actions.Single(a => a.Name == "retry").DisabledReason.Should().Contain("progress storage is unavailable");
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        await act.Should().ThrowAsync<ConsoleJobServiceUnavailableException>();
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
        await queue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTest]
    public async Task RetryAsync_TilePackageStorageProbeCancelled_PropagatesCancellation()
    {
        const string jobId = "tpk-storage-cancel-1";
        var job = ConsoleJobImportRetryTests.TilePackageJob(jobId, "staged-file-1");
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(jobId, Arg.Any<CancellationToken>()).Returns(job);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.ExistsAsync("staged-file-1", Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new OperationCanceledException());
        using var services = BuildServices(
            store,
            new UniversalProgressStore(),
            s => s.AddSingleton(Substitute.For<IJobQueue>()).AddSingleton(storage));

        var act = async () => await ConsoleJobRetryGuardTests.CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ServiceProvider BuildServices(
        IExecutionJobStore store,
        IUniversalProgressStore progressStore,
        Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(progressStore)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore());
        configure(services);
        return services.BuildServiceProvider();
    }
}
