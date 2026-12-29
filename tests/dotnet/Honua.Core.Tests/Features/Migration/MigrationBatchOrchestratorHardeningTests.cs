// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Features.Migration;

public sealed class MigrationBatchOrchestratorHardeningTests
{
    private const string ServiceUrl = "https://example.test/gis/rest/services/City/MapServer";

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StartAsync_CyclicDependencies_ThrowsArgumentException()
    {
        var catalog = Substitute.For<IMigrationBatchRunCatalog>();
        var jobs = Substitute.For<IDistributedImportJobManager>();
        var importService = Substitute.For<IGeoservicesImportService>();
        using var harness = CreateHarness(catalog, jobs, importService);
        var request = new MigrationBatchStartRequest
        {
            SourceKind = "geoservices",
            SourceUrl = ServiceUrl,
            Layers = [LayerSpec("a", 0, "b"), LayerSpec("b", 1, "a")]
        };

        var act = () => harness.Orchestrator.StartAsync(request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*cycle*");
        await catalog.DidNotReceiveWithAnyArgs().CreateAsync(default!, default, default!, default);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StartAsync_UnknownDependency_ThrowsArgumentException()
    {
        var catalog = Substitute.For<IMigrationBatchRunCatalog>();
        var jobs = Substitute.For<IDistributedImportJobManager>();
        var importService = Substitute.For<IGeoservicesImportService>();
        using var harness = CreateHarness(catalog, jobs, importService);
        var request = new MigrationBatchStartRequest
        {
            SourceKind = "geoservices",
            SourceUrl = ServiceUrl,
            Layers = [LayerSpec("a", 0, "missing")]
        };

        var act = () => harness.Orchestrator.StartAsync(request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*unknown*");
        await catalog.DidNotReceiveWithAnyArgs().CreateAsync(default!, default, default!, default);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_StrandedPendingChildrenWithUnsatisfiableDeps_FailsBatch()
    {
        var batch = RunningBatch("batch-stranded");
        List<MigrationBatchChildRecord> children =
        [
            Child("batch-stranded", "a") with { Ordinal = 0, DependsOn = ["b"] },
            Child("batch-stranded", "b") with { Ordinal = 1, DependsOn = ["a"] }
        ];
        var catalog = CreateCatalog(batch, children);
        using var harness = CreateHarness(catalog, Substitute.For<IDistributedImportJobManager>(), Substitute.For<IGeoservicesImportService>());

        var result = await harness.Orchestrator.AdvanceAsync("batch-stranded");

        result!.Status.Should().Be(MigrationBatchRunStatus.Failed);
        result.StatusNote.Should().Contain("unsatisfiable");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_RunningChildWithExpiredProgress_MarksChildFailed()
    {
        var staleUpdated = DateTimeOffset.UtcNow - MigrationBatchOrchestrator.MissingProgressGraceWindow - TimeSpan.FromMinutes(5);
        var batch = RunningBatch("batch-expired");
        var runningChild = Child("batch-expired", "a") with
        {
            Status = MigrationBatchChildStatus.Running,
            JobId = "job-expired",
            UpdatedAt = staleUpdated
        };
        var jobs = CreateJobsWithMissingProgress("job-expired");
        var catalog = CreateCatalog(batch, [runningChild]);
        using var harness = CreateHarness(catalog, jobs, Substitute.For<IGeoservicesImportService>());

        var result = await harness.Orchestrator.AdvanceAsync("batch-expired");

        result!.Status.Should().Be(MigrationBatchRunStatus.Failed);
        await catalog.Received(1).UpdateChildAsync(
            "batch-expired",
            0,
            MigrationBatchChildStatus.Failed,
            "job-expired",
            null,
            Arg.Is<string?>(s => s != null && s.Contains("expired", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<DateTimeOffset>(),
            null,
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_WhenRelationshipApplyDoesNotExecute_DoesNotSetRelationshipsAppliedTrue()
    {
        var batch = RunningBatch("batch-rel") with { ApplyRelationships = true };
        var succeededChild = SucceededChild("batch-rel");
        bool? recorded = null;
        var catalog = CreateCatalog(batch, [succeededChild], "{ invalid json");
        catalog.When(c => c.UpdateBatchAsync(
                "batch-rel",
                Arg.Any<MigrationBatchRunStatus>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<DateTimeOffset?>(),
                Arg.Any<bool?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<MigrationFidelityDifference[]?>(),
                Arg.Any<CancellationToken>()))
            .Do(call => recorded = call.ArgAt<bool?>(6));
        using var harness = CreateHarness(catalog, Substitute.For<IDistributedImportJobManager>(), Substitute.For<IGeoservicesImportService>());

        var result = await harness.Orchestrator.AdvanceAsync("batch-rel");

        recorded.Should().BeNull();
        result!.RelationshipsApplied.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_ConcurrentCallsAtTerminalRollUp_ApplyRelationshipsOnce()
    {
        var batch = RunningBatch("batch-race") with { ApplyRelationships = true };
        var catalog = CreateCatalog(batch, [SucceededChild("batch-race")], MinimalManifestBody());
        var gate = new ApplyGate();
        var importService = CreateGatedImportService(gate);
        using var harness = CreateHarness(catalog, Substitute.For<IDistributedImportJobManager>(), importService);

        var first = harness.Orchestrator.AdvanceAsync("batch-race");
        await gate.Started.Task;
        var second = await harness.Orchestrator.AdvanceAsync("batch-race");
        gate.Release.SetResult();
        var completed = await first;

        gate.Calls.Should().Be(1);
        second!.Status.Should().Be(MigrationBatchRunStatus.Running);
        completed!.RelationshipsApplied.Should().BeTrue();
    }

    private static IDistributedImportJobManager CreateJobsWithMissingProgress(string jobId)
    {
        var progressStore = Substitute.For<IDistributedProgressStore<GeoservicesImportProgress>>();
        progressStore.GetProgressAsync(jobId, Arg.Any<CancellationToken>()).Returns((GeoservicesImportProgress?)null);
        var jobs = Substitute.For<IDistributedImportJobManager>();
        jobs.ProgressStore.Returns(progressStore);
        return jobs;
    }

    private static IMigrationBatchRunCatalog CreateCatalog(
        MigrationBatchRunRecord initialBatch,
        List<MigrationBatchChildRecord> children,
        string? manifestBody = null)
    {
        var batch = initialBatch;
        var catalog = Substitute.For<IMigrationBatchRunCatalog>();
        catalog.GetAsync(batch.BatchId, Arg.Any<CancellationToken>()).Returns(_ => batch);
        catalog.GetChildrenAsync(batch.BatchId, Arg.Any<CancellationToken>()).Returns(children);
        catalog.GetManifestBodyAsync(batch.BatchId, Arg.Any<CancellationToken>()).Returns(manifestBody);
        catalog.UpdateChildAsync(
                batch.BatchId, Arg.Any<int>(), Arg.Any<MigrationBatchChildStatus>(), Arg.Any<string?>(),
                Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => children[call.ArgAt<int>(1)] with { Status = call.ArgAt<MigrationBatchChildStatus>(2), StatusNote = call.ArgAt<string?>(5) });
        catalog.UpdateBatchAsync(
                batch.BatchId, Arg.Any<MigrationBatchRunStatus>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<DateTimeOffset?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<MigrationFidelityDifference[]?>(), Arg.Any<CancellationToken>())
            .Returns(call => batch = ApplyBatchUpdate(batch, call));
        return catalog;
    }

    private static MigrationBatchRunRecord ApplyBatchUpdate(MigrationBatchRunRecord batch, NSubstitute.Core.CallInfo call)
        => batch with
        {
            Status = call.ArgAt<MigrationBatchRunStatus>(1),
            FailedChildren = call.ArgAt<int>(3),
            RelationshipsApplied = call.ArgAt<bool?>(6) ?? batch.RelationshipsApplied,
            StatusNote = call.ArgAt<string?>(7) ?? batch.StatusNote
        };

    private static IGeoservicesImportService CreateGatedImportService(ApplyGate gate)
    {
        var importService = Substitute.For<IGeoservicesImportService>();
        importService.ApplyRelationshipsAsync(
                Arg.Any<MigrationManifestArtifact>(),
                Arg.Any<IReadOnlyDictionary<string, int>>(),
                Arg.Any<IMetadataV2GraphStore?>(),
                Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                gate.IncrementCalls();
                gate.Started.TrySetResult();
                await gate.Release.Task;
                return Array.Empty<MigrationRelationshipApplyOutcome>();
            });
        return importService;
    }

    private static OrchestratorHarness CreateHarness(
        IMigrationBatchRunCatalog catalog,
        IDistributedImportJobManager jobs,
        IGeoservicesImportService importService)
    {
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton(jobs);
        services.AddSingleton(importService);
        var provider = services.BuildServiceProvider();
        var orchestrator = new MigrationBatchOrchestrator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MigrationBatchOrchestrator>.Instance);
        return new OrchestratorHarness(orchestrator, provider);
    }

    private static string MinimalManifestBody()
        => JsonSerializer.Serialize(
            new MigrationManifestArtifact
            {
                SourceKind = "geoservices-rest",
                Source = new MigrationSourceIdentity
                {
                    DisplayName = "City",
                    BaseUrl = ServiceUrl,
                    ServiceType = "MapServer"
                },
                Summary = new MigrationManifestSummary(),
                TargetResources = [],
                FidelityMatrix = new MigrationFidelityMatrix { Cells = [] }
            },
            MigrationEvidencePackJsonContext.Default.MigrationManifestArtifact);

    private static MigrationBatchRunRecord RunningBatch(string batchId) => new()
    {
        BatchId = batchId,
        SourceKind = "geoservices",
        SourceUrl = ServiceUrl,
        Status = MigrationBatchRunStatus.Running,
        StartedAt = DateTimeOffset.UtcNow,
        TotalChildren = 1
    };

    private static MigrationBatchLayerSpec LayerSpec(string resourceId, int layerId, params string[] dependsOn) => new()
    {
        SourceResourceId = resourceId,
        ServiceUrl = ServiceUrl,
        LayerId = layerId,
        TableName = $"layer_{resourceId}",
        DependsOn = dependsOn
    };

    internal static MigrationBatchChildRecord SucceededChild(string batchId)
        => Child(batchId, "a") with
        {
            Status = MigrationBatchChildStatus.Succeeded,
            PublishedLayerId = 10,
            FidelityVerdict = MigrationFidelityVerdicts.FullFidelity
        };

    private static MigrationBatchChildRecord Child(string batchId, string resourceId) => new()
    {
        BatchId = batchId,
        Ordinal = 0,
        SourceResourceId = resourceId,
        ServiceUrl = ServiceUrl,
        SourceLayerId = 0,
        TableName = $"layer_{resourceId}",
        DependsOn = [],
        Status = MigrationBatchChildStatus.Pending,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private sealed class ApplyGate
    {
        private int _calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => _calls;
        public void IncrementCalls() => Interlocked.Increment(ref _calls);
    }

    private sealed class OrchestratorHarness(MigrationBatchOrchestrator orchestrator, ServiceProvider provider) : IDisposable
    {
        public MigrationBatchOrchestrator Orchestrator { get; } = orchestrator;

        public void Dispose() => provider.Dispose();
    }
}
