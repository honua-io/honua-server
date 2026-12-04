// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Import;

[Protocol(TestProtocols.TestQuality)]
public sealed class UniversalImportJobServiceInterruptionTests
{
    private readonly ComparingInMemoryProgressStore _progress = new();
    private readonly SteppingTimeProvider _clock = new();
    private readonly InMemoryLeaseStore _leases;

    public UniversalImportJobServiceInterruptionTests() => _leases = new InMemoryLeaseStore(_clock);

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
    }

    private UniversalImportJobService CreateServer(BlockingFileImportService? importService = null)
        => UniversalImportJobServiceTests.CreateService(
            importService ?? new BlockingFileImportService(), _progress, new InProcessImportJobLeases(_leases));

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
                OverwriteExisting = mode == ImportLoadMode.Replace,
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

    private sealed class BlockingFileImportService : IFileImportService, IInterruptedImportCleanup
    {
        public List<string> Discarded { get; } = [];

        public ImportLimits Limits { get; } = new();

        public Task DiscardStagingAsync(ImportProgress interruptedJob, CancellationToken cancellationToken)
        {
            Discarded.Add(interruptedJob.JobId);
            return Task.CompletedTask;
        }

        public SupportedFileFormat? DetectFormat(string fileName) => SupportedFileFormat.GeoJson;

        public string[] GetSupportedExtensions() => [".geojson"];

        public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
            => ImportFileAsync(request, progress: null, cancellationToken);

        public async Task<ImportResult> ImportFileAsync(
            ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("An infinite delay returned.");
        }

        public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(new FilePreview { Format = SupportedFileFormat.GeoJson, TotalFeatureCount = 0 });
    }
}
