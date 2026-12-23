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
using Honua.Infrastructure.Progress;
using Honua.Migration;
using Honua.Server.Features.Admin.Jobs;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ConsoleJobImportRetryTests
{
    [UnitTest]
    public async Task RetryAsync_GeoServerImportFailed_ReopensProgressSoExecutorRunsAgain()
    {
        const string jobId = "geoserver-import-1";
        var request = new GeoServerImportRequest
        {
            JobId = jobId,
            GeoServerRestUrl = "http://127.0.0.1/geoserver/rest",
            TargetHonuaUrl = "http://127.0.0.1/honua"
        };
        var job = ImportJob(jobId, ExecutionJobKind.GeoServerImport, JsonSerializer.Serialize(request, GeoServerImportApiJsonContext.Default.GeoServerImportRequest));
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, FailedGeoServerProgress(jobId));
        var importService = SucceedingGeoServerImport(request);
        ExecutionJobRecord? retried = null;
        using var services = BuildServices(CreateJobStore(job, updated => retried = updated), progressStore, s => s.AddSingleton(importService));

        await ConsoleJobRetryGuardTests.CreateConsole(services).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        AssertGeoServerProgressReopened((await progressStore.GetProgressAsync<GeoServerImportProgress>(jobId))!);
        var result = await CreateGeoServerExecutor(services, progressStore).ExecuteAsync(
            retried! with { Status = ExecutionJobStatus.Running, ClaimedBy = "worker", AttemptCount = 2 },
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await importService.Received(1).ImportConfigurationAsync(
            Arg.Any<GeoServerImportRequest>(), Arg.Any<IProgress<GeoServerImportProgress>?>(), Arg.Any<CancellationToken>());
        (await progressStore.GetProgressAsync<GeoServerImportProgress>(jobId))!.Status.Should().Be(GeoServerImportStatus.Completed);
    }

    [UnitTest]
    public async Task RetryAsync_GeoservicesImportUncommittedFailed_ReopensProgressSoExecutorRunsAgain()
    {
        const string jobId = "geoservices-import-1";
        var request = new GeoservicesImportRequest
        {
            JobId = jobId,
            ServiceUrl = "https://example.com/geoservices/rest/services/Parcels/FeatureServer",
            LayerId = 0,
            TableName = "parcels_retry"
        };
        var job = ImportJob(jobId, ExecutionJobKind.GeoservicesImport, JsonSerializer.Serialize(request, GeoservicesImportJsonContext.Default.GeoservicesImportRequest));
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, UncommittedGeoservicesFailure(jobId));
        var importService = SucceedingGeoservicesImport(request);
        ExecutionJobRecord? retried = null;
        using var services = BuildServices(CreateJobStore(job, updated => retried = updated), progressStore, s => s.AddSingleton(importService));

        await ConsoleJobRetryGuardTests.CreateConsole(services).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        AssertGeoservicesProgressReopened((await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId))!);
        var executor = new GeoservicesImportJobExecutor(
            services.GetRequiredService<IServiceScopeFactory>(),
            new GeoservicesImportJobManager(progressStore, NullLogger<GeoservicesImportJobManager>.Instance),
            NullLogger<GeoservicesImportJobExecutor>.Instance);
        var result = await executor.ExecuteAsync(
            retried! with { Status = ExecutionJobStatus.Running, ClaimedBy = "worker", AttemptCount = 2 },
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await importService.Received(1).ImportLayerAsync(
            Arg.Any<GeoservicesImportRequest>(), Arg.Any<IProgress<GeoservicesImportProgress>?>(), Arg.Any<CancellationToken>());
        (await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId))!.Status.Should().Be(GeoservicesImportStatus.Completed);
    }

    [UnitTest]
    public async Task RetryAsync_GeoservicesImportWithCommittedData_RefusesRetryAndPreservesProgress()
    {
        const string jobId = "geoservices-committed-1";
        var job = ImportJob(jobId, ExecutionJobKind.GeoservicesImport, "{}");
        var committed = CommittedGeoservicesFailure(jobId);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, committed);
        var store = CreateJobStore(job, _ => { });
        using var services = BuildServices(store, progressStore);

        await AssertRetryRefusedAsync(services, jobId, "committed");

        (await progressStore.GetProgressAsync<GeoservicesImportProgress>(jobId)).Should().Be(committed);
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
    }

    [UnitTest]
    public async Task RetryAsync_GeoservicesImportWithCommittedEffectReference_RefusesRetryWithoutProgress()
    {
        const string jobId = "geoservices-receipt-1";
        var job = ImportJob(jobId, ExecutionJobKind.GeoservicesImport, "{}") with
        {
            CommittedEffectReferences = [$"honua:import:{jobId}:committed"]
        };
        var store = CreateJobStore(job, _ => { });
        using var services = BuildServices(store, new UniversalProgressStore());

        await AssertRetryRefusedAsync(services, jobId, "committed");

        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
    }

    [UnitTest]
    public async Task RetryAsync_TileCachePackageImportWithStagedPackage_ReopensProgressSoWorkerCanWrite()
    {
        const string jobId = "tpk-import-staged-1";
        var job = TilePackageJob(jobId, "staged-file-1") with { Status = ExecutionJobStatus.Cancelled };
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, TerminalTileProgress(jobId, OperationStatus.Cancelled));
        var storage = Substitute.For<ICloudFileStorage>();
        storage.ExistsAsync("staged-file-1", Arg.Any<CancellationToken>()).Returns(true);
        using var services = BuildServices(CreateJobStore(job, _ => { }), progressStore, s => s.AddSingleton(storage));

        await ConsoleJobRetryGuardTests.CreateConsole(services).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        var reopened = (await progressStore.GetProgressAsync<TileOperationProgress>(jobId))!;
        AssertTileProgressReopened(reopened);
        await CreateTileImportQueue(progressStore).ProgressStore.SetProgressAsync(jobId, reopened with
        {
            Status = OperationStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            TileCacheId = "cache-1"
        });
        (await progressStore.GetProgressAsync<TileOperationProgress>(jobId))!.Status.Should().Be(OperationStatus.Completed);
    }

    [UnitTest]
    public async Task RetryAsync_TileCachePackageImportWithoutStagedPackage_RefusesRetryAndPreservesProgress()
    {
        const string jobId = "tpk-import-missing-1";
        var job = TilePackageJob(jobId, "deleted-staged-file");
        var failed = TerminalTileProgress(jobId, OperationStatus.Failed);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, failed);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.ExistsAsync("deleted-staged-file", Arg.Any<CancellationToken>()).Returns(false);
        var store = CreateJobStore(job, _ => { });
        using var services = BuildServices(store, progressStore, s => s.AddSingleton(storage));

        await AssertRetryRefusedAsync(services, jobId, "staged tile-cache package");

        (await progressStore.GetProgressAsync<TileOperationProgress>(jobId)).Should().Be(failed);
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
    }

    private static async Task AssertRetryRefusedAsync(ServiceProvider services, string jobId, string expectedMessage)
    {
        var console = ConsoleJobRetryGuardTests.CreateConsole(services);
        var actions = await console.GetActionsAsync(new DefaultHttpContext(), jobId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), jobId, null, null, CancellationToken.None);
        var act = async () => await console.RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        var retryAction = actions!.Actions.Single(a => a.Name == "retry");
        retryAction.Allowed.Should().BeFalse();
        retryAction.DisabledReason.Should().Contain(expectedMessage);
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        diagnostics.Attempt.Retry.DisabledReason.Should().Contain(expectedMessage);
        await act.Should().ThrowAsync<ConsoleJobConflictException>().WithMessage($"*{expectedMessage}*");
        await services.GetRequiredService<IJobQueue>().DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    private static void AssertGeoServerProgressReopened(GeoServerImportProgress reopened)
    {
        reopened.Status.Should().Be(GeoServerImportStatus.Queued);
        reopened.ResourcesProcessed.Should().Be(0);
        reopened.FailedResources.Should().Be(0);
        reopened.ErrorMessage.Should().BeNull();
        reopened.CompletedAt.Should().BeNull();
        reopened.Warnings.Should().BeEmpty();
        reopened.ApplyExecution.Should().BeNull();
    }

    private static void AssertGeoservicesProgressReopened(GeoservicesImportProgress reopened)
    {
        reopened.Status.Should().Be(GeoservicesImportStatus.Queued);
        reopened.FeaturesProcessed.Should().Be(0);
        reopened.ErrorMessage.Should().BeNull();
        reopened.ErrorCode.Should().BeNull();
        reopened.CompletedAt.Should().BeNull();
        reopened.Warnings.Should().BeEmpty();
    }

    private static void AssertTileProgressReopened(TileOperationProgress reopened)
    {
        reopened.Status.Should().Be(OperationStatus.Queued);
        reopened.ErrorMessage.Should().BeNull();
        reopened.CompletedAt.Should().BeNull();
        reopened.ProcessedTiles.Should().Be(0);
        reopened.TileCacheId.Should().BeNull();
    }

    private static IGeoServerImportService SucceedingGeoServerImport(GeoServerImportRequest request)
    {
        var importService = Substitute.For<IGeoServerImportService>();
        importService.ImportConfigurationAsync(
                Arg.Any<GeoServerImportRequest>(), Arg.Any<IProgress<GeoServerImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(new GeoServerImportResult
            {
                Success = true,
                SourceGeoServerUrl = request.GeoServerRestUrl,
                TargetHonuaUrl = request.TargetHonuaUrl,
                WorkspacesImported = 2
            });
        return importService;
    }

    private static IGeoservicesImportService SucceedingGeoservicesImport(GeoservicesImportRequest request)
    {
        var importService = Substitute.For<IGeoservicesImportService>();
        importService.ImportLayerAsync(
                Arg.Any<GeoservicesImportRequest>(), Arg.Any<IProgress<GeoservicesImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(GeoservicesImportResult.CreateSuccess("parcels_retry", request.ServiceUrl, 0, 5, 0, duration: TimeSpan.FromSeconds(1)));
        return importService;
    }

    private static GeoServerImportJobExecutor CreateGeoServerExecutor(ServiceProvider services, IUniversalProgressStore progressStore)
    {
        var hostEnvironment = Substitute.For<IHostEnvironment>();
        hostEnvironment.EnvironmentName.Returns("Test");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [GeoServerImportExecutionSettings.AllowUnsafeLocalUrlsInTestEnvironmentKey] = "true"
            })
            .Build();
        return new GeoServerImportJobExecutor(
            config,
            hostEnvironment,
            services.GetRequiredService<IServiceScopeFactory>(),
            new GeoServerImportJobManager(progressStore, NullLogger<GeoServerImportJobManager>.Instance),
            NullLogger<GeoServerImportJobExecutor>.Instance);
    }

    private static ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress> CreateTileImportQueue(
        IUniversalProgressStore progressStore)
        => new(
            new ImportExecutionJobKindSpec<TileCachePackageImportJobRequest, TileOperationProgress>(
                ExecutionJobKind.TileCachePackageImport,
                TileCachePackageJsonContext.Default.TileCachePackageImportJobRequest,
                UniversalProgressJsonContext.Default.TileOperationProgress,
                p => TileCachePackageImportJobs.IsTerminal(p.Status),
                (p, _) => p),
            new DistributedProgressStoreAdapter<TileOperationProgress>(progressStore),
            progressStore,
            null,
            null,
            NullLogger.Instance);

    internal static ExecutionJobRecord TilePackageJob(string jobId, string packageFileId)
    {
        var request = new TileCachePackageImportJobRequest
        {
            JobId = jobId,
            PackageFileId = packageFileId,
            FileName = "sample.tpkx",
            TilesetId = "tileset-1"
        };
        return ImportJob(
            jobId,
            ExecutionJobKind.TileCachePackageImport,
            JsonSerializer.Serialize(request, TileCachePackageJsonContext.Default.TileCachePackageImportJobRequest));
    }

    internal static ExecutionJobRecord ImportJob(string jobId, ExecutionJobKind kind, string requestJson) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Failed,
        AttemptCount = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        RetryPolicy = new JobRetryPolicy { MaxAttempts = 3 },
        Spec = new ExecutionJobSpec
        {
            Kind = kind,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = "import-test",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["honua.import.request"] = requestJson
            }
        }
    };

    private static GeoServerImportProgress FailedGeoServerProgress(string jobId) =>
        GeoServerImportProgress.CreateInitial(jobId, "http://127.0.0.1/geoserver/rest", "http://127.0.0.1/honua") with
        {
            Status = GeoServerImportStatus.Failed,
            ResourcesProcessed = 4,
            FailedResources = 1,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            Warnings = ["old warning"],
            ApplyExecution = new MigrationApplyExecutionArtifact
            {
                SourceKind = "geoserver",
                Source = new MigrationSourceIdentity { DisplayName = "geoserver", BaseUrl = "http://127.0.0.1/geoserver/rest" },
                PlanFingerprint = "fp",
                ReplayToken = "rt",
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Summary = new MigrationApplyExecutionSummary { TotalStepCount = 1, FailedStepCount = 1 }
            },
            CurrentPhase = "Import failed"
        };

    private static GeoservicesImportProgress UncommittedGeoservicesFailure(string jobId) =>
        GeoservicesImportProgress.CreateInitial(
            jobId, "https://example.com/geoservices/rest/services/Parcels/FeatureServer", 0, "parcels_retry") with
        {
            Status = GeoservicesImportStatus.Failed,
            DataCommitted = false,
            FeaturesProcessed = 12,
            FailedFeatures = 1,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            ErrorCode = "IMPORT_ERR",
            Warnings = ["old warning"],
            CurrentPhase = "Import failed"
        };

    private static GeoservicesImportProgress CommittedGeoservicesFailure(string jobId) =>
        UncommittedGeoservicesFailure(jobId) with { DataCommitted = true };

    internal static TileOperationProgress TerminalTileProgress(string jobId, OperationStatus status) =>
        TileOperationProgress.CreateInitial(jobId, TileCachePackageImportJobs.Operation, "tileset-1", null, null) with
        {
            Status = status,
            TotalTiles = 10,
            ProcessedTiles = 5,
            SuccessfulTiles = 4,
            FailedTiles = 1,
            TileCacheId = "old-cache",
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            Warnings = ["old warning"],
            CurrentPhase = "Import failed"
        };

    private static IExecutionJobStore CreateJobStore(ExecutionJobRecord job, Action<ExecutionJobRecord> onSaved)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onSaved(call.Arg<ExecutionJobRecord>());
                return true;
            });
        return store;
    }

    private static ServiceProvider BuildServices(
        IExecutionJobStore store,
        IUniversalProgressStore progressStore,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton(progressStore)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore());
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
