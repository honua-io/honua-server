// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Import.TileCachePackage;
using Honua.Infrastructure.Progress;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ImportExecutionJobQueueProgressTests
{
    [UnitTest]
    public async Task SetProgressAsync_WhenLeaseLostWithNoCancellationToken_ReturnsImmediatelyWithoutSpinning()
    {
        var universal = Substitute.For<IUniversalProgressStore>();
        var jobStore = Substitute.For<IExecutionJobStore>();
        var initial = TileOperationProgress.CreateInitial("job-1", "package-import", "tileset-1", null, null) with
        {
            Status = OperationStatus.Processing
        };
        universal.GetProgressAsync<TileOperationProgress>("job-1", Arg.Any<CancellationToken>())
            .Returns(initial);
        universal.TryReplaceProgressAsync(
                Arg.Any<OperationProgressWrite>(),
                Arg.Any<IOperationProgress?>(),
                Arg.Any<CancellationToken>())
            .Returns(ProgressCompareAndSetResult.LeaseLost);

        var queue = CreateQueue(universal, jobStore);
        var fenced = queue.ProgressStoreForAttempt(RunningAttemptJob("job-1", "worker-1", 1));

        await fenced.SetProgressAsync("job-1", initial with { CurrentPhase = "Stale" }, cancellationToken: CancellationToken.None);

        await universal.Received(1).TryReplaceProgressAsync(
            Arg.Any<OperationProgressWrite>(),
            Arg.Any<IOperationProgress?>(),
            Arg.Any<CancellationToken>());
        await universal.Received(1).GetProgressAsync<TileOperationProgress>("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SetProgressAsync_WhenStatusMismatchPersistsWithNoCancellationToken_StopsAfterBoundedAttempts()
    {
        var universal = Substitute.For<IUniversalProgressStore>();
        var initial = TileOperationProgress.CreateInitial("job-2", "package-import", "tileset-1", null, null) with
        {
            Status = OperationStatus.Processing
        };
        universal.GetProgressAsync<TileOperationProgress>("job-2", Arg.Any<CancellationToken>())
            .Returns(initial);
        universal.TryReplaceProgressAsync(
                Arg.Any<OperationProgressWrite>(),
                Arg.Any<IOperationProgress?>(),
                Arg.Any<CancellationToken>())
            .Returns(ProgressCompareAndSetResult.StatusMismatch(initial));

        var queue = CreateQueue(universal, jobStore: null);

        await queue.ProgressStore.SetProgressAsync("job-2", initial with { CurrentPhase = "Retry" }, cancellationToken: CancellationToken.None);

        await universal.Received(16).TryReplaceProgressAsync(
            Arg.Any<OperationProgressWrite>(),
            Arg.Any<IOperationProgress?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SetProgressAsync_WhenStoreReturnsNotFound_ReturnsImmediatelyWithoutSpinning()
    {
        var universal = Substitute.For<IUniversalProgressStore>();
        var initial = TileOperationProgress.CreateInitial("job-3", "package-import", "tileset-1", null, null) with
        {
            Status = OperationStatus.Processing
        };
        universal.GetProgressAsync<TileOperationProgress>("job-3", Arg.Any<CancellationToken>())
            .Returns((TileOperationProgress?)null);
        universal.TryReplaceProgressAsync(
                Arg.Any<OperationProgressWrite>(),
                Arg.Any<IOperationProgress?>(),
                Arg.Any<CancellationToken>())
            .Returns(ProgressCompareAndSetResult.NotFound);

        var queue = CreateQueue(universal, jobStore: null);

        await queue.ProgressStore.SetProgressAsync("job-3", initial, cancellationToken: CancellationToken.None);

        await universal.Received(1).TryReplaceProgressAsync(
            Arg.Any<OperationProgressWrite>(),
            Arg.Any<IOperationProgress?>(),
            Arg.Any<CancellationToken>());
    }

    private static ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress> CreateQueue(
        IUniversalProgressStore universal,
        IExecutionJobStore? jobStore)
        => new(
            new ImportExecutionJobKindSpec<TileCachePackageImportJobRequest, TileOperationProgress>(
                ExecutionJobKind.TileCachePackageImport,
                TileCachePackageJsonContext.Default.TileCachePackageImportJobRequest,
                UniversalProgressJsonContext.Default.TileOperationProgress,
                p => TileCachePackageImportJobs.IsTerminal(p.Status),
                (p, _) => p),
            new DistributedProgressStoreAdapter<TileOperationProgress>(universal),
            universal,
            jobStore,
            jobQueue: null,
            NullLogger.Instance);

    private static ExecutionJobRecord RunningAttemptJob(string jobId, string workerId, int attempt) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Running,
        ClaimedBy = workerId,
        AttemptCount = attempt,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.TileCachePackageImport,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = "tile-package-import"
        }
    };
}
