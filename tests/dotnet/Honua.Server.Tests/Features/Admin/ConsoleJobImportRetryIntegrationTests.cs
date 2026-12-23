// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Infrastructure.Progress;
using Honua.Migration;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.Infrastructure.Progress;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ConsoleJobImportRetryIntegrationTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/retry")]
    public async Task RetryAsync_UncommittedGeoservicesImport_ReopensDurableProgressAndRunsExecutor()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(ConsoleJobImportRetryIntegrationTests));
        const string jobId = "durable-geoservices-retry-1";
        var request = NewGeoservicesRequest(jobId, "parcels_durable");
        var jobStore = harness.CreateJobStore();
        var progressStore = harness.CreateProgressStore();
        await SeedGeoservicesJobAsync(jobStore, progressStore, UncommittedFailure(jobId, request));
        var importService = SucceedingGeoservicesImport(request);
        await using var services = BuildServer(harness, s => s.AddSingleton(importService));

        await ConsoleJobRetryGuardTests.CreateConsole(services).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        (await jobStore.GetAsync(jobId))!.Status.Should().Be(ExecutionJobStatus.Queued);
        (await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId))!.Status.Should().Be(GeoservicesImportStatus.Queued);
        var result = await ExecuteGeoservicesRetryAsync(services, new GeoservicesSeed(jobStore, progressStore, request));
        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await importService.Received(1).ImportLayerAsync(
            Arg.Any<GeoservicesImportRequest>(), Arg.Any<IProgress<GeoservicesImportProgress>?>(), Arg.Any<CancellationToken>());
        (await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId))!.Status.Should().Be(GeoservicesImportStatus.Completed);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/retry")]
    public async Task RetryAsync_CommittedGeoservicesImport_RefusesDurableRetryWithoutChangingState()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(ConsoleJobImportRetryIntegrationTests));
        const string jobId = "durable-geoservices-committed-1";
        var request = NewGeoservicesRequest(jobId, "parcels_committed");
        var jobStore = harness.CreateJobStore();
        var progressStore = harness.CreateProgressStore();
        await SeedGeoservicesJobAsync(jobStore, progressStore, UncommittedFailure(jobId, request) with { DataCommitted = true });
        await using var services = BuildServer(harness, _ => { });

        var act = async () => await ConsoleJobRetryGuardTests.CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobConflictException>().WithMessage("*committed*");
        (await jobStore.GetAsync(jobId))!.Status.Should().Be(ExecutionJobStatus.Failed);
        var stored = (await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId))!;
        stored.Status.Should().Be(GeoservicesImportStatus.Failed);
        stored.DataCommitted.Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/retry")]
    public async Task RetryAsync_TileCachePackageImport_ReopensDurableProgressOnlyWhenStagedPackageExists()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(ConsoleJobImportRetryIntegrationTests));
        const string missingJobId = "durable-tpk-missing-1";
        const string stagedJobId = "durable-tpk-staged-1";
        var jobStore = harness.CreateJobStore();
        var progressStore = harness.CreateProgressStore();
        await jobStore.SetAsync(ConsoleJobImportRetryTests.TilePackageJob(missingJobId, "missing-pkg"));
        await progressStore.SetProgressAsync(missingJobId, ConsoleJobImportRetryTests.TerminalTileProgress(missingJobId, OperationStatus.Failed));
        await jobStore.SetAsync(ConsoleJobImportRetryTests.TilePackageJob(stagedJobId, "staged-pkg") with { Status = ExecutionJobStatus.Cancelled });
        await progressStore.SetProgressAsync(stagedJobId, ConsoleJobImportRetryTests.TerminalTileProgress(stagedJobId, OperationStatus.Cancelled));
        var storage = Substitute.For<ICloudFileStorage>();
        storage.ExistsAsync("missing-pkg", Arg.Any<CancellationToken>()).Returns(false);
        storage.ExistsAsync("staged-pkg", Arg.Any<CancellationToken>()).Returns(true);
        await using var services = BuildServer(harness, s => s.AddSingleton(storage));
        var console = ConsoleJobRetryGuardTests.CreateConsole(services);

        var missingAct = async () => await console.RetryAsync(new DefaultHttpContext(), missingJobId, CancellationToken.None);
        await missingAct.Should().ThrowAsync<ConsoleJobConflictException>().WithMessage("*staged tile-cache package*");
        (await jobStore.GetAsync(missingJobId))!.Status.Should().Be(ExecutionJobStatus.Failed);
        (await progressStore.GetProgressAsync<TileOperationProgress>(missingJobId))!.Status.Should().Be(OperationStatus.Failed);

        await console.RetryAsync(new DefaultHttpContext(), stagedJobId, CancellationToken.None);
        (await jobStore.GetAsync(stagedJobId))!.Status.Should().Be(ExecutionJobStatus.Queued);
        (await progressStore.GetProgressAsync<TileOperationProgress>(stagedJobId))!.Status.Should().Be(OperationStatus.Queued);
    }

    private static GeoservicesImportRequest NewGeoservicesRequest(string jobId, string tableName) => new()
    {
        JobId = jobId,
        ServiceUrl = "https://example.com/geoservices/rest/services/Parcels/FeatureServer",
        LayerId = 0,
        TableName = tableName
    };

    private static IGeoservicesImportService SucceedingGeoservicesImport(GeoservicesImportRequest request)
    {
        var importService = Substitute.For<IGeoservicesImportService>();
        importService.ImportLayerAsync(
                Arg.Any<GeoservicesImportRequest>(), Arg.Any<IProgress<GeoservicesImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(GeoservicesImportResult.CreateSuccess(request.TableName, request.ServiceUrl, 0, 7, 0, duration: TimeSpan.FromSeconds(1)));
        return importService;
    }

    private sealed record GeoservicesSeed(
        IExecutionJobStore JobStore,
        IUniversalProgressStore ProgressStore,
        GeoservicesImportRequest Request);

    private static async Task SeedGeoservicesJobAsync(
        PostgresExecutionJobStore jobStore,
        PostgresUniversalProgressStore progressStore,
        GeoservicesImportProgress progress)
    {
        var request = NewGeoservicesRequest(progress.JobId, progress.TableName);
        await jobStore.SetAsync(ConsoleJobImportRetryTests.ImportJob(
            progress.JobId,
            ExecutionJobKind.GeoservicesImport,
            JsonSerializer.Serialize(request, GeoservicesImportJsonContext.Default.GeoservicesImportRequest)));
        await progressStore.SetProgressAsync(progress.JobId, progress);
    }

    private static async Task<JobExecutionResult> ExecuteGeoservicesRetryAsync(
        ServiceProvider services,
        GeoservicesSeed seed)
    {
        var manager = new GeoservicesImportJobManager(seed.ProgressStore, NullLogger<GeoservicesImportJobManager>.Instance, seed.JobStore);
        var executor = new GeoservicesImportJobExecutor(
            services.GetRequiredService<IServiceScopeFactory>(),
            manager,
            NullLogger<GeoservicesImportJobExecutor>.Instance);
        var claimed = (await seed.JobStore.GetAsync(seed.Request.JobId!))! with
        {
            Status = ExecutionJobStatus.Running,
            ClaimedBy = "worker",
            AttemptCount = 2
        };
        await seed.JobStore.SetAsync(claimed);
        return await executor.ExecuteAsync(claimed, Substitute.For<IJobExecutionContext>(), CancellationToken.None);
    }

    private static ServiceProvider BuildServer(ControlPlaneStateHarness harness, Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection()
            .AddSingleton<IExecutionJobStore>(harness.CreateJobStore())
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton<IUniversalProgressStore>(harness.CreateProgressStore())
            .AddSingleton(harness.Leases);
        configure(services);
        return services.BuildServiceProvider();
    }

    private static GeoservicesImportProgress UncommittedFailure(string jobId, GeoservicesImportRequest request) =>
        GeoservicesImportProgress.CreateInitial(jobId, request.ServiceUrl, request.LayerId, request.TableName) with
        {
            Status = GeoservicesImportStatus.Failed,
            DataCommitted = false,
            FeaturesProcessed = 3,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            CurrentPhase = "Import failed"
        };
}
