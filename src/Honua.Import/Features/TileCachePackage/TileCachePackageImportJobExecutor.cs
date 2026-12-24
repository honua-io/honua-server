// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.TileCachePackage.Domain;
using Honua.Core.Features.TileCachePackage.Services;
using Honua.Import.FileImport;
using Honua.Infrastructure.Progress;
using Honua.Migration;
using Microsoft.Extensions.Options;

namespace Honua.Import.TileCachePackage;

// Runs a queued package import: the package is read back from shared file storage, imported, and the
// staged copy is removed once the outcome is final.
internal sealed partial class TileCachePackageImportJobExecutor(
    IServiceScopeFactory scopeFactory,
    TileCachePackageImportJobs jobs,
    ILogger<TileCachePackageImportJobExecutor> logger) : IJobExecutor
{
    private static readonly TimeSpan Retention = ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress>.Retention;

    public ExecutionJobKind Kind => ExecutionJobKind.TileCachePackageImport;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var progressStore = jobs.ProgressStoreForAttempt(job);
        var progress = await progressStore.GetProgressAsync(job.OperationId, cancellationToken).ConfigureAwait(false)
            ?? TileOperationProgress.CreateInitial(job.OperationId, TileCachePackageImportJobs.Operation, null, null, null);
        if (TileCachePackageImportJobs.IsTerminal(progress.Status))
        {
            return progress.Status == OperationStatus.Completed
                ? JobExecutionResult.Succeeded()
                : JobExecutionResult.Failed(progress.ErrorMessage ?? "Import failed.") with { IsRetryable = false };
        }

        var run = new PackageImportRun(job.OperationId, progressStore, progress);
        if (jobs.ReadRequest(job) is not { } request)
        {
            return await FailAsync(run, "Import request not found.").ConfigureAwait(false);
        }

        await run.Store.SetProgressAsync(run.JobId, progress with { Status = OperationStatus.Processing, CurrentPhase = "Importing package" }, Retention, cancellationToken)
            .ConfigureAwait(false);
        return await ImportAsync(run, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobExecutionResult> ImportAsync(PackageImportRun run, TileCachePackageImportJobRequest request, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<ICloudFileStorage>();
        var tempPath = PrivateTempFile.NewPath("honua-tpk-job-", ".tmp");
        var staging = new PackageStaging(scope.ServiceProvider, request, tempPath);
        try
        {
            var stageFailure = await StagePackageAsync(staging, cancellationToken).ConfigureAwait(false);
            if (stageFailure is not null)
            {
                await DeleteStagedPackageAsync(storage, request.PackageFileId).ConfigureAwait(false);
                return await FailAsync(run, stageFailure).ConfigureAwait(false);
            }

            try
            {
                var result = await ImportTempPackageAsync(staging, cancellationToken).ConfigureAwait(false);
                await run.Store.SetProgressAsync(run.JobId, CompletedProgress(run, result), Retention, CancellationToken.None)
                    .ConfigureAwait(false);
                await DeleteStagedPackageAsync(storage, request.PackageFileId).ConfigureAwait(false);
                return JobExecutionResult.Succeeded();
            }
            catch (Exception ex) when (IsPermanentPackageFailure(ex) && TileCachePackageEndpoints.DescribeImportFailure(ex) is { } message)
            {
                LogImportRejected(logger, run.JobId, ex);
                await DeleteStagedPackageAsync(storage, request.PackageFileId).ConfigureAwait(false);
                return await FailAsync(run, message).ConfigureAwait(false);
            }
        }
        finally
        {
            TileCachePackageEndpoints.TryDelete(tempPath);
        }
    }

    private static TileOperationProgress CompletedProgress(PackageImportRun run, TileCachePackageImportResult result)
        => run.Initial with
        {
            Status = OperationStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            TileCacheId = result.TileCacheId,
            TileMatrixSetId = result.TileMatrixSet,
            TotalTiles = result.TilesImported,
            ProcessedTiles = result.TilesImported,
            SuccessfulTiles = result.TilesImported,
            CurrentPhase = "Completed",
        };

    internal readonly record struct PackageStaging(
        IServiceProvider Services,
        TileCachePackageImportJobRequest Request,
        string TempPath);

    internal static bool IsPermanentPackageFailure(Exception ex)
        => ex is not (IOException and not EndOfStreamException);

    internal static async Task<string?> StagePackageAsync(
        PackageStaging staging,
        CancellationToken cancellationToken)
    {
        var maxPackageBytes = staging.Services.GetService<IOptions<LimitsOptions>>()?.Value.Imports.MaxTilePackageSize
            ?? TileCachePackageEndpoints.DefaultMaxPackageBytes;
        await using var source = await staging.Services.GetRequiredService<ICloudFileStorage>()
            .DownloadAsync(staging.Request.PackageFileId, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return "The staged package is no longer available.";
        }

        await using var temp = PrivateTempFile.Create(staging.TempPath, FileOptions.SequentialScan);
        var copiedBytes = await BoundedStreamCopy.CopyAsync(
            new BoundedStreamCopyRequest(source, temp, maxPackageBytes),
            cancellationToken).ConfigureAwait(false);
        return copiedBytes is null ? "The staged package exceeds the maximum allowed package size." : null;
    }

    private static async Task<TileCachePackageImportResult> ImportTempPackageAsync(
        PackageStaging staging,
        CancellationToken cancellationToken)
    {
        await using var package = new FileStream(staging.TempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        return await staging.Services.GetRequiredService<TileCachePackageImportService>().ImportAsync(new TileCachePackageImportRequest
        {
            Package = package,
            FileName = staging.Request.FileName,
            TilesetId = staging.Request.TilesetId,
            MinZoom = staging.Request.MinZoom,
            MaxZoom = staging.Request.MaxZoom,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JobExecutionResult> FailAsync(PackageImportRun run, string message)
    {
        await run.Store.SetProgressAsync(run.JobId, run.Initial with
        {
            Status = OperationStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = message,
            CurrentPhase = "Import failed",
        }, Retention, CancellationToken.None).ConfigureAwait(false);
        return JobExecutionResult.InvalidInput(message);
    }

    private async Task DeleteStagedPackageAsync(ICloudFileStorage storage, string fileId)
    {
        try
        {
            await storage.DeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogStagedPackageNotDeleted(logger, fileId, ex);
        }
    }

    [LoggerMessage(EventId = 3391, Level = LogLevel.Warning, Message = "Queued tile-cache package import {JobId} was rejected.")]
    private static partial void LogImportRejected(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(EventId = 3392, Level = LogLevel.Warning, Message = "Staged tile-cache package {FileId} could not be deleted.")]
    private static partial void LogStagedPackageNotDeleted(ILogger logger, string fileId, Exception exception);

    private sealed record PackageImportRun(string JobId, IDistributedProgressStore<TileOperationProgress> Store, TileOperationProgress Initial);
}
