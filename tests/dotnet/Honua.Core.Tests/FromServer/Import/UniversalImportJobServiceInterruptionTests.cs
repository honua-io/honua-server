// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Import;

[Protocol(TestProtocols.TestQuality)]
public sealed class UniversalImportJobServiceInterruptionTests
{
    private readonly SteppingTimeProvider _clock = new();
    private readonly InMemoryLeaseStore _leases;
    private readonly ComparingInMemoryProgressStore _progress;

    public UniversalImportJobServiceInterruptionTests()
    {
        _leases = new InMemoryLeaseStore(_clock);
        _progress = new ComparingInMemoryProgressStore { Leases = _leases };
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task InterruptRunningJobs_GracefulStop_EndsTheJobFailedWithTheRestartReason()
    {
        using var server = CreateServer();
        var jobId = await QueueBlockedImportAsync(server, ImportLoadMode.Replace);

        await server.InterruptRunningJobsAsync(CancellationToken.None);

        var progress = (await server.GetProgressAsync(jobId))!;
        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorCode.Should().Be(UniversalImportJobService.InterruptedErrorCode);
        progress.ErrorMessage.Should().Contain("server restart").And.Contain("no data was changed");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task FailAbandonedJobs_JobOfALiveServer_IsLeftRunningUntilThatServerStops()
    {
        using var running = CreateServer();
        using var starting = CreateServer();
        var jobId = await QueueBlockedImportAsync(running, ImportLoadMode.Append);

        (await starting.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(0);
        (await starting.GetProgressAsync(jobId))!.Status.Should().Be(ImportStatus.Processing);

        _clock.Advance(running.Leases!.Duration / 2);
        await running.Leases.RenewAsync(CancellationToken.None);
        _clock.Advance(running.Leases.Duration / 2 + TimeSpan.FromSeconds(1));
        (await starting.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(0, "the running server renewed its lease");

        _clock.Advance(running.Leases.Duration);
        (await starting.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(1, "the running server stopped renewing");
        var progress = (await starting.GetProgressAsync(jobId))!;
        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorCode.Should().Be(UniversalImportJobService.InterruptedErrorCode);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task RenewLeases_AfterAPeerTookTheLapsedLease_StopsTheJobWithoutOverwritingThePeersStatus()
    {
        using var running = CreateServer();
        using var starting = CreateServer();
        var jobId = await QueueBlockedImportAsync(running, ImportLoadMode.Append);
        _clock.Advance(running.Leases!.Duration * 2);
        await starting.Leases!.TryClaimAsync(jobId, CancellationToken.None);

        await running.RenewLeasesAsync(CancellationToken.None);
        await running.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        (await running.GetProgressAsync(jobId))!.Status.Should().Be(ImportStatus.Processing, "the peer that holds the lease reports the job");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PausedServer_AfterAPeerFailedTheJobAndReleasedTheLease_StopsAndLeavesThePeersReceipt()
    {
        using var paused = CreateServer();
        using var peer = CreateServer();
        var jobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Append);
        await TakeOverAfterPauseAsync(paused, peer);

        await paused.RenewLeasesAsync(CancellationToken.None);

        await paused.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await ShouldKeepThePeersReceiptAsync(jobId);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PausedServer_ProgressReportedAfterTheTakeover_DoesNotChangeThePeersReceipt()
    {
        var importService = new BlockingFileImportService();
        using var paused = CreateServer(importService);
        using var peer = CreateServer();
        var jobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Append);
        await TakeOverAfterPauseAsync(paused, peer);

        importService.Continue(async (_, progress, cancellationToken) =>
        {
            progress!.Report(ImportProgress.CreateInitial(jobId, "parcels", SupportedFileFormat.GeoJson) with { FeaturesProcessed = 7 });
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("An infinite delay returned.");
        });

        await paused.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await ShouldKeepThePeersReceiptAsync(jobId);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PausedServer_ReplaceReachingItsCommitAfterTheTakeover_RollsBackAndLeavesThePeersReceipt()
    {
        var importService = new BlockingFileImportService();
        using var paused = CreateServer(importService);
        using var peer = CreateServer();
        var jobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Replace);
        await TakeOverAfterPauseAsync(paused, peer);
        var committed = false;

        importService.Continue(async (request, _, cancellationToken) =>
        {
            var scope = new ImportCommitScope { Transaction = new object(), Schema = "public", PhysicalTable = "parcels", FeatureCount = 1 };
            await (request.CommitParticipant?.Invoke(scope, cancellationToken) ?? ValueTask.CompletedTask);
            committed = true;
            return ImportResult.CreateSuccess("parcels", SupportedFileFormat.GeoJson, featureCount: 1);
        });

        await paused.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        committed.Should().BeFalse("the swap must roll back once another server reported the job");
        (await ShouldKeepThePeersReceiptAsync(jobId)).ErrorMessage.Should().Contain("no data was changed");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task FailAbandonedJobs_JobLeftByAStoppedServer_IsFailedOnceAndItsStagingDiscarded()
    {
        var importService = new BlockingFileImportService();
        using var starting = CreateServer(importService);
        var abandoned = ImportProgress.CreateInitial("left-behind", "parcels", SupportedFileFormat.GeoJson) with
        {
            Status = ImportStatus.Processing,
            Runner = ImportJobRunners.InProcess,
            LoadMode = ImportLoadMode.Upsert,
            Leased = true,
            TenantId = "owner",
        };
        await _progress.SetProgressAsync(abandoned.JobId, abandoned);
        var finished = abandoned with { JobId = "finished", Status = ImportStatus.Completed };
        await _progress.SetProgressAsync(finished.JobId, finished);
        var unleased = abandoned with { JobId = "durable-runner-job", Leased = false };
        await _progress.SetProgressAsync(unleased.JobId, unleased);

        (await starting.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(1);
        (await starting.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(0);

        var progress = (await starting.GetProgressAsync(abandoned.JobId))!;
        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorMessage.Should().Contain("rows committed before the restart were kept");
        (await starting.GetProgressAsync(finished.JobId))!.Status.Should().Be(ImportStatus.Completed);
        (await starting.GetProgressAsync(unleased.JobId))!.Status.Should().Be(ImportStatus.Processing, "a job no lease covers is left to its own runner");
        importService.Discarded.Should().Equal(abandoned.JobId);
        importService.CleanupTenants.Should().Equal("owner");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task FailAbandonedJobs_TargetStillLockedByADelayedImportSession_LeavesTheJobToThatSession()
    {
        using var paused = CreateServer();
        var peerImports = new BlockingFileImportService { TargetLockedByAnImportSession = true };
        using var peer = CreateServer(peerImports);
        var jobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Replace);
        _clock.Advance(paused.Leases!.Duration * 2);

        (await peer.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(0);

        (await peer.GetProgressAsync(jobId))!.Status.Should().Be(ImportStatus.Processing);
        peerImports.Discarded.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task FailAbandonedJobs_ReplaceThatCommittedBeforeItsServerStopped_ReportsTheNewDataInPlace()
    {
        using var stopped = CreateServer();
        var peerImports = new BlockingFileImportService();
        using var peer = CreateServer(peerImports);
        var jobId = await QueueBlockedImportAsync(stopped, ImportLoadMode.Replace);
        peerImports.CommittedJobs.Add(jobId);
        _clock.Advance(stopped.Leases!.Duration * 2);

        (await peer.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(1);

        var progress = (await peer.GetProgressAsync(jobId))!;
        progress.ErrorMessage.Should().Contain("holds the new data").And.NotContain("no data was changed");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ProcessJobAsync_QueuedJobFailedByPeerBeforeStarting_AbortsWithoutImporting()
    {
        var importService = new BlockingFileImportService();
        using var paused = CreateServer(importService, new ImportLimits { MaxConcurrentBackgroundJobs = 1, MaxBackgroundJobQueueDepth = 4 });
        using var peer = CreateServer();
        var firstJobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Append);
        var secondJobId = await paused.QueueImportAsync(
            new ImportRequest { FileStream = new MemoryStream([0x01]), FileName = "parcels.geojson", TableName = "parcels", TargetSrid = 4326, LoadMode = ImportLoadMode.Append },
            fileSize: 1);
        _clock.Advance(paused.Leases!.Duration * 2);
        (await peer.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(2);

        importService.Continue((_, _, _) => Task.FromResult(ImportResult.CreateSuccess("parcels", SupportedFileFormat.GeoJson, featureCount: 1)));

        await paused.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        importService.ImportedReportIds.Should().Equal(firstJobId);
        await ShouldKeepThePeersReceiptAsync(secondJobId);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PausedServer_ClaimDroppedWithoutStop_StopsJobOnNextProgressWrite()
    {
        var importService = new BlockingFileImportService();
        using var paused = CreateServer(importService);
        using var peer = CreateServer();
        var jobId = await QueueBlockedImportAsync(paused, ImportLoadMode.Append);
        await TakeOverAfterPauseAsync(paused, peer);
        (await paused.Leases!.ConfirmAsync(jobId, CancellationToken.None)).Should().BeFalse();

        importService.Continue(async (_, progress, cancellationToken) =>
        {
            progress!.Report(ImportProgress.CreateInitial(jobId, "parcels", SupportedFileFormat.GeoJson) with { FeaturesProcessed = 7 });
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("An infinite delay returned.");
        });

        await paused.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await ShouldKeepThePeersReceiptAsync(jobId);
    }

    private UniversalImportJobService CreateServer(BlockingFileImportService? importService = null, ImportLimits? limits = null)
    {
        if (limits is null)
        {
            return UniversalImportJobServiceTests.CreateService(
                importService ?? new BlockingFileImportService(), _progress, new InProcessImportJobLeases(_leases));
        }

        var services = new ServiceCollection();
        var importer = importService ?? new BlockingFileImportService();
        services.AddSingleton<IFileImportService>(importer);
        services.AddSingleton<IInterruptedImportCleanup>(importer);
        var provider = services.BuildServiceProvider();
        return new UniversalImportJobService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            _progress,
            new NoopPerformanceMonitor(),
            NullLogger<UniversalImportJobService>.Instance,
            limits: limits)
        {
            Leases = new InProcessImportJobLeases(_leases),
        };
    }

    private async Task TakeOverAfterPauseAsync(UniversalImportJobService paused, UniversalImportJobService peer)
    {
        _clock.Advance(paused.Leases!.Duration * 2);
        (await peer.FailAbandonedJobsAsync(CancellationToken.None)).Should().Be(1);
    }

    private async Task<ImportProgress> ShouldKeepThePeersReceiptAsync(string jobId)
    {
        var progress = (await _progress.GetProgressAsync<ImportProgress>(jobId))!;
        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorCode.Should().Be(UniversalImportJobService.InterruptedErrorCode);
        progress.FeaturesProcessed.Should().NotBe(7, "a progress report after the takeover is refused");
        return progress;
    }

    private static async Task<string> QueueBlockedImportAsync(UniversalImportJobService server, ImportLoadMode mode)
    {
        var jobId = await server.QueueImportAsync(
            new ImportRequest
            {
                FileStream = new MemoryStream([0x01]),
                FileName = "parcels.geojson",
                TableName = "parcels",
                TargetSrid = 4326,
                LoadMode = mode,
                KeyColumns = mode == ImportLoadMode.Upsert ? ["id"] : [],
            },
            fileSize: 1);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while ((await server.GetProgressAsync(jobId))?.Status != ImportStatus.Processing)
        {
            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the job should start processing");
            await Task.Delay(10);
        }

        return jobId;
    }

    private sealed class SteppingTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private delegate Task<ImportResult> ImportStep(ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken);

    private sealed class BlockingFileImportService : IFileImportService, IInterruptedImportCleanup
    {
        private readonly TaskCompletionSource<ImportStep> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Discarded { get; } = [];

        public List<string?> CleanupTenants { get; } = [];

        public List<string?> ImportedReportIds { get; } = [];

        public bool TargetLockedByAnImportSession { get; set; }

        public HashSet<string> CommittedJobs { get; } = [];

        public void Continue(ImportStep step) => _next.TrySetResult(step);

        public ImportLimits Limits { get; } = new();

        public Task<IInterruptedImportTarget?> TryHoldTargetAsync(ImportProgress interruptedJob, CancellationToken cancellationToken)
        {
            CleanupTenants.Add(BackgroundJobTenant.Current);
            return Task.FromResult<IInterruptedImportTarget?>(TargetLockedByAnImportSession
                ? null
                : new HeldTarget(this, interruptedJob.JobId) { DataCommitted = CommittedJobs.Contains(interruptedJob.JobId) });
        }

        public SupportedFileFormat? DetectFormat(string fileName) => SupportedFileFormat.GeoJson;

        public string[] GetSupportedExtensions() => [".geojson"];

        public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
            => ImportFileAsync(request, progress: null, cancellationToken);

        public async Task<ImportResult> ImportFileAsync(
            ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken = default)
        {
            ImportedReportIds.Add(request.ReportId);
            var step = await _next.Task.WaitAsync(cancellationToken);
            return await step(request, progress, cancellationToken);
        }

        public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(new FilePreview { Format = SupportedFileFormat.GeoJson, TotalFeatureCount = 0 });

        private sealed class HeldTarget(BlockingFileImportService service, string jobId) : IInterruptedImportTarget
        {
            public bool DataCommitted { get; init; }

            public Task DiscardStagingAsync(CancellationToken cancellationToken)
            {
                service.Discarded.Add(jobId);
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
