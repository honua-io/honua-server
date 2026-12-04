// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.Migration;

namespace Honua.Import.TileCachePackage;

// A package too large to import inside the request runs as a durable job on the shared import queue;
// its progress is a tile operation the operations endpoint already reports.
internal sealed class TileCachePackageImportJobs
{
    internal const string Operation = "package-import";

    private readonly ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress> _jobs;

    private TileCachePackageImportJobs(
        ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress> jobs,
        bool canQueue)
    {
        _jobs = jobs;
        CanQueue = canQueue;
    }

    public bool CanQueue { get; }

    internal IDistributedProgressStore<TileOperationProgress> ProgressStore => _jobs.ProgressStore;

    public static TileCachePackageImportJobs Create(IServiceProvider services)
    {
        var progressStore = services.GetRequiredService<IUniversalProgressStore>();
        var jobStore = services.GetService<IExecutionJobStore>();
        var jobQueue = services.GetService<IJobQueue>();
        var jobs = new ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress>(
            new ImportExecutionJobKindSpec<TileCachePackageImportJobRequest, TileOperationProgress>(
                ExecutionJobKind.TileCachePackageImport,
                TileCachePackageJsonContext.Default.TileCachePackageImportJobRequest,
                UniversalProgressJsonContext.Default.TileOperationProgress,
                progress => IsTerminal(progress.Status),
                ProjectEndedJob),
            new DistributedProgressStoreAdapter<TileOperationProgress>(progressStore),
            progressStore,
            jobStore,
            jobQueue,
            services.GetRequiredService<ILogger<TileCachePackageImportJobs>>());
        return new TileCachePackageImportJobs(jobs, jobStore is not null && jobQueue is not null);
    }

    public Task SubmitAsync(TileCachePackageImportJobRequest request, CancellationToken cancellationToken)
        => _jobs.SubmitAsync(new ImportExecutionSubmission<TileCachePackageImportJobRequest, TileOperationProgress>
        {
            JobId = request.JobId,
            Request = request,
            InitialProgress = TileOperationProgress.CreateInitial(request.JobId, Operation, request.TilesetId, layerId: null, tileMatrixSetId: null),
            WorkloadName = "tile-package-import",
            TenantId = request.TenantId,
        }, cancellationToken);

    internal TileCachePackageImportJobRequest? ReadRequest(ExecutionJobRecord job) => _jobs.ReadRequest(job);

    internal IDistributedProgressStore<TileOperationProgress> ProgressStoreForAttempt(ExecutionJobRecord job)
        => _jobs.ProgressStoreForAttempt(job);

    internal static bool IsTerminal(OperationStatus status)
        => status is OperationStatus.Completed or OperationStatus.Failed or OperationStatus.Cancelled;

    // The worker writes the terminal progress itself; this covers a worker that stopped first.
    private static TileOperationProgress ProjectEndedJob(TileOperationProgress progress, ExecutionJobRecord job)
        => job.Status == ExecutionJobStatus.Cancelled
            ? progress with
            {
                Status = OperationStatus.Cancelled,
                CompletedAt = job.CompletedAt ?? job.UpdatedAt,
                CurrentPhase = "Import cancelled",
            }
            : progress with
            {
                Status = OperationStatus.Failed,
                CompletedAt = job.CompletedAt ?? job.UpdatedAt,
                ErrorMessage = job.ErrorMessage ?? "Import failed.",
                CurrentPhase = "Import failed",
            };
}

internal sealed record TileCachePackageImportJobRequest
{
    public required string JobId { get; init; }
    public required string PackageFileId { get; init; }
    public required string FileName { get; init; }
    public required string TilesetId { get; init; }
    public int? MinZoom { get; init; }
    public int? MaxZoom { get; init; }
    public string? TenantId { get; init; }
}

internal sealed record TileCachePackageImportJobAccepted
{
    public required string JobId { get; init; }
    public required string StatusUrl { get; init; }
    public required string CancelUrl { get; init; }
}
