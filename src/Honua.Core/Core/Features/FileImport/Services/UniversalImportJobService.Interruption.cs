// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.FileImport.Services;

internal sealed partial class UniversalImportJobService
{
    internal const string InterruptedErrorCode = "import.interrupted";

    private static readonly TimeSpan ProgressRetention = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _leaseLost = new(StringComparer.Ordinal);
    private int _interrupting;

    public InProcessImportJobLeases? Leases { get; init; }

    private bool IsInterrupting => Volatile.Read(ref _interrupting) == 1;

    // A replace or create swaps in its staging table in one step, so a rerun is safe; an append or upsert may already have committed rows.
    internal static ImportProgress AsInterrupted(ImportProgress progress)
        => InterruptedProgress(
            progress,
            progress.LoadMode?.SwapsInWholeTable() != true
                ? "The import was interrupted by a server restart; rows committed before the restart were kept. Check the table before running the import again."
                : "The import was interrupted by a server restart; no data was changed. Run the import again.");

    internal static ImportProgress AsInterruptedAfterCommit(ImportProgress progress)
        => InterruptedProgress(
            progress,
            progress.LoadMode?.SwapsInWholeTable() != true
                ? "The import was interrupted by a server restart; rows committed before the restart were kept. Check the table before running the import again."
                : "The server restarted after the import's new data was committed and before its result was recorded; the table holds the new data. Check the table before running the import again.");

    private static ImportProgress InterruptedProgress(ImportProgress progress, string errorMessage)
        => progress with
        {
            Status = ImportStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorCode = InterruptedErrorCode,
            ErrorMessage = errorMessage,
            CurrentPhase = "Interrupted by a server restart",
        };

    // A graceful stop ends every job this server runs with a terminal status instead of leaving it processing.
    public async Task InterruptRunningJobsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _interrupting, 1);
        foreach (var cts in _cancellationTokens.Values)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The job finished between the snapshot and the cancel.
            }
        }

        await WhenRunningJobsEndAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task WhenRunningJobsEndAsync() => Task.WhenAll(_running.Values);

    // Once the importer has returned, the job is finishing and its outcome is fixed, so a cancel is refused.
    private CancellationTokenSource? CloseToCancellation(string jobId)
        => _cancellationTokens.TryRemove(jobId, out var cts) ? cts : null;

    // Fails jobs a stopped server left queued or processing. A job whose lease is still held belongs to a live server and is left alone.
    public async Task<int> FailAbandonedJobsAsync(CancellationToken cancellationToken)
    {
        if (Leases is not { } leases)
        {
            return 0;
        }

        var failed = 0;
        foreach (var job in await _progressStore.GetActiveOperationsAsync<ImportProgress>(OperationType.Import, cancellationToken).ConfigureAwait(false))
        {
            if (job.Status is not (ImportStatus.Queued or ImportStatus.Processing)
                || !job.Leased || _jobs.ContainsKey(job.JobId)
                || !await leases.TryClaimAsync(job.JobId, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                failed += await FailAbandonedJobAsync(job, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }
            finally
            {
                await leases.ReleaseAsync(job.JobId).ConfigureAwait(false);
            }
        }

        return failed;
    }

    // The target is held before the status is written, so an import session that is only delayed, not stopped,
    // keeps its job, and a replace that committed just before its server stopped is reported as committed.
    private async Task<bool> FailAbandonedJobAsync(ImportProgress job, CancellationToken cancellationToken)
    {
        using var jobTenant = BackgroundJobTenant.Begin(job.TenantId);
        using var scope = _scopeFactory.CreateScope();
        var cleanup = scope.ServiceProvider.GetService<IInterruptedImportCleanup>();
        await using var target = cleanup is null ? null : await cleanup.TryHoldTargetAsync(job, cancellationToken).ConfigureAwait(false);
        if (cleanup is not null && target is null)
        {
            return false;
        }

        var interrupted = target?.DataCommitted == true ? AsInterruptedAfterCommit(job) : AsInterrupted(job);
        var write = new OperationProgressWrite(job.JobId, interrupted, ProgressRetention) { LeaseFence = Leases?.ClaimFor(job.JobId) };
        var outcome = await _progressStore.TrySetProgressAsync(write, ((IOperationProgress)job).Status, cancellationToken).ConfigureAwait(false);
        if (outcome.Outcome != ProgressCompareAndSetOutcome.Updated)
        {
            return false;
        }

        if (target is not null)
        {
            await target.DiscardStagingAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    // A job whose lease another server took is that server's to report; this one stops without writing a status.
    public async Task RenewLeasesAsync(CancellationToken cancellationToken)
    {
        if (Leases is not { } leases)
        {
            return;
        }

        foreach (var jobId in await leases.RenewAsync(cancellationToken).ConfigureAwait(false))
        {
            await StopLostJobAsync(jobId).ConfigureAwait(false);
        }
    }

    private async Task StopLostJobAsync(string jobId)
    {
        _leaseLost[jobId] = 0;
        if (_cancellationTokens.TryGetValue(jobId, out var cts))
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The job finished between the lookup and the cancel.
            }
        }
    }

    // Every write of a running job is conditional in the store: the stored status must be the one this job
    // last saw and, with leases, this server must still hold the job's claim. A refusal means another server
    // has reported the job, so this one stops it and writes nothing further.
    private async Task<bool> TryWriteOwnedProgressAsync(ImportProgress next, OperationStatus expected)
    {
        var claim = Leases?.ClaimFor(next.JobId);
        if (Leases is not null && claim is null)
        {
            await StopLostJobAsync(next.JobId).ConfigureAwait(false);
            return false;
        }

        var write = new OperationProgressWrite(next.JobId, next, ProgressRetention) { LeaseFence = claim };
        var outcome = await _progressStore.TrySetProgressAsync(write, expected, CancellationToken.None).ConfigureAwait(false);
        if (outcome.Outcome is ProgressCompareAndSetOutcome.LeaseLost or ProgressCompareAndSetOutcome.StatusMismatch)
        {
            await StopLostJobAsync(next.JobId).ConfigureAwait(false);
        }

        return outcome.Outcome == ProgressCompareAndSetOutcome.Updated;
    }

    private Task<bool> TryAdvanceProgressAsync(ImportProgress next, ImportProgress current)
        => current.Status is ImportStatus.Completed or ImportStatus.Failed or ImportStatus.Cancelled
            ? Task.FromResult(false)
            : TryWriteOwnedProgressAsync(next, ((IOperationProgress)current).Status);

    private Task<bool> WriteReportedProgressAsync(ImportProgress progress)
        => TryWriteOwnedProgressAsync(progress, OperationStatus.Processing);

    // A replace or create commits only after this server confirms, inside the swap transaction, that it still
    // holds the job's lease; a job a peer already reported interrupted rolls back and never swaps in its table.
    private ImportRequest FenceCommit(ImportRequest request, string jobId)
    {
        if (Leases is not { } leases || !request.LoadMode.SwapsInWholeTable())
        {
            return request;
        }

        var participant = request.CommitParticipant;
        return request with
        {
            CommitParticipant = async (scope, cancellationToken) =>
            {
                if (!await leases.ConfirmAsync(jobId, cancellationToken).ConfigureAwait(false))
                {
                    await StopLostJobAsync(jobId).ConfigureAwait(false);
                    throw new OperationCanceledException("This server no longer holds the import job's lease.");
                }

                if (participant is not null)
                {
                    await participant(scope, cancellationToken).ConfigureAwait(false);
                }
            },
        };
    }

    // The lease is taken before the receipt exists, so no peer can sweep a job it sees before this server tracks it.
    private async Task WriteLeasedInitialProgressAsync(ImportProgress initialProgress, CancellationToken cancellationToken)
    {
        var jobId = initialProgress.JobId;
        if (Leases is { } leases && !await leases.TryClaimAsync(jobId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Import job '{jobId}' could not take its lease.");
        }

        try
        {
            await WriteInitialProgressAsync(initialProgress, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await (Leases?.ReleaseAsync(jobId) ?? Task.CompletedTask).ConfigureAwait(false);
            throw;
        }
    }

    // Retried a bounded number of times for transient store failures; an unreachable store fails the queue call.
    private async Task WriteInitialProgressAsync(ImportProgress initialProgress, CancellationToken cancellationToken)
    {
        const int MaxQueueAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _progressStore.SetProgressAsync(initialProgress.JobId, initialProgress, ProgressRetention, cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                UniversalImportJobLog.ProgressUpdateFailed(_logger, initialProgress.JobId, ex);
                if (attempt >= MaxQueueAttempts)
                {
                    throw;
                }
            }
        }
    }

    private void Track(string jobId, Task run)
    {
        _running[jobId] = run;
        _ = run.ContinueWith(
            finished => _running.TryRemove(new KeyValuePair<string, Task>(jobId, finished)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<CompletedImportOutcome> CompleteImportResultAsync(
        TerminalProgressContext context,
        CompletedImportRun run)
    {
        var licenseStopped = run.Result.Success && context.LicenseCancellation.IsCancellationRequested;
        var status = licenseStopped ? "failed" : run.Result.Success ? "completed" : "failed";
        await TryDrainProgressWriterAsync(context.JobId, context.ProgressWriter).ConfigureAwait(false);
        var failedFeatures = await PersistCompletedImportProgressAsync(context, run).ConfigureAwait(false);
        LogCompletedImportResult(context, run, failedFeatures ?? 0);
        return new CompletedImportOutcome(status, failedFeatures);
    }

    private async Task<int?> PersistCompletedImportProgressAsync(
        TerminalProgressContext context,
        CompletedImportRun run)
    {
        const int maxAttempts = 3;
        int? failedFeatures = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var current = await _progressStore.GetProgressAsync<ImportProgress>(context.JobId, CancellationToken.None).ConfigureAwait(false);
                failedFeatures = current?.FailedFeatures ?? 0;
                if (current is not null)
                {
                    var finalProgress = BuildFinalImportProgress(current, run, context.LicenseCancellation);
                    await TryAdvanceProgressAsync(finalProgress, current).ConfigureAwait(false);
                }

                return failedFeatures;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                UniversalImportJobLog.ProgressUpdateFailed(_logger, context.JobId, ex);
            }
        }

        return failedFeatures;
    }

    private static ImportProgress BuildFinalImportProgress(
        ImportProgress current,
        CompletedImportRun run,
        CancellationToken licenseCancellation)
    {
        var result = run.Result;
        var licenseStopped = result.Success && licenseCancellation.IsCancellationRequested;
        var clientErrorMessage = licenseStopped
            ? "license expired; imported rows were already committed"
            : result.Success ? result.ErrorMessage : BackgroundImportFailure.From(result).Message;
        return current with
        {
            Status = licenseStopped ? ImportStatus.Failed : result.Success ? ImportStatus.Completed : ImportStatus.Failed,
            Schema = result.Success && !licenseStopped ? result.Schema : null,
            PhysicalTableName = result.Success && !licenseStopped ? result.PhysicalTableName : null,
            ConnectionId = null,
            FeaturesProcessed = result.FeatureCount,
            BatchesCommitted = result.Success ? current.BatchesCommitted : 0,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = clientErrorMessage,
            ErrorCode = licenseStopped ? null : result.ErrorCode,
            Warnings = result.Warnings,
            DetectedSrid = result.DetectedSrid,
            SourceSrid = result.SourceSrid,
            StoredSrid = result.StoredSrid,
            Reprojected = result.Reprojected,
            CurrentPhase = licenseStopped
                ? "Failed: license expired after data was committed"
                : result.Success ? "Import completed" : "Import failed",
        };
    }

    private void LogCompletedImportResult(
        TerminalProgressContext context,
        CompletedImportRun run,
        int failedFeatures)
    {
        var result = run.Result;
        var state = run.State;
        if (result.Success && context.LicenseCancellation.IsCancellationRequested)
        {
            UniversalImportJobLog.JobFailed(_logger, context.JobId, state.TableName, state.Format, state.FileSize,
                "license expired; imported rows were already committed", run.Elapsed.TotalMilliseconds);
        }
        else if (result.Success)
        {
            UniversalImportJobLog.JobCompleted(_logger, context.JobId, state.TableName, state.Format, state.FileSize,
                result.FeatureCount, failedFeatures, run.Elapsed.TotalMilliseconds);
        }
        else
        {
            UniversalImportJobLog.JobFailed(_logger, context.JobId, state.TableName, state.Format, state.FileSize,
                result.ErrorMessage ?? "Import failed", run.Elapsed.TotalMilliseconds);
        }
    }

    private async Task<int?> TryPersistCancelledProgressAsync(TerminalProgressContext context)
    {
        try
        {
            await TryDrainProgressWriterAsync(context.JobId, context.ProgressWriter).ConfigureAwait(false);
            var current = await _progressStore.GetProgressAsync<ImportProgress>(context.JobId, CancellationToken.None).ConfigureAwait(false);
            if (current is not null && !_leaseLost.ContainsKey(context.JobId))
            {
                var licenseExpired = context.LicenseCancellation.IsCancellationRequested;
                var next = IsInterrupting && !licenseExpired
                    ? AsInterrupted(current)
                    : current with
                    {
                        Status = licenseExpired ? ImportStatus.Failed : ImportStatus.Cancelled,
                        ErrorMessage = licenseExpired ? "license expired" : current.ErrorMessage,
                        CurrentPhase = licenseExpired ? "Failed: license expired; partial import is incomplete" : "Cancelled",
                        CompletedAt = DateTimeOffset.UtcNow,
                    };
                await TryAdvanceProgressAsync(next, current).ConfigureAwait(false);
            }

            return current?.FailedFeatures;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UniversalImportJobLog.ProgressUpdateFailed(_logger, context.JobId, ex);
            return null;
        }
    }

    private async Task<int?> TryPersistExceptionProgressAsync(TerminalProgressContext context, Exception exception)
    {
        try
        {
            await TryDrainProgressWriterAsync(context.JobId, context.ProgressWriter).ConfigureAwait(false);
            var current = await _progressStore.GetProgressAsync<ImportProgress>(context.JobId, CancellationToken.None).ConfigureAwait(false);
            if (current is not null)
            {
                var failure = BackgroundImportFailure.From(exception);
                var next = current with
                {
                    Status = ImportStatus.Failed,
                    CompletedAt = DateTimeOffset.UtcNow,
                    ErrorCode = failure.Code,
                    ErrorMessage = context.LicenseCancellation.IsCancellationRequested ? "license expired" : failure.Message,
                };
                await TryAdvanceProgressAsync(next, current).ConfigureAwait(false);
            }

            return current?.FailedFeatures;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UniversalImportJobLog.ProgressUpdateFailed(_logger, context.JobId, ex);
            return null;
        }
    }

    private async Task TryDrainProgressWriterAsync(string jobId, SerializedImportProgressWriter? progressWriter)
    {
        if (progressWriter is null)
        {
            return;
        }

        try
        {
            await progressWriter.CloseAndDrainAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UniversalImportJobLog.ProgressUpdateFailed(_logger, jobId, ex);
        }
    }

    private readonly record struct TerminalProgressContext(
        string JobId,
        SerializedImportProgressWriter? ProgressWriter,
        CancellationToken LicenseCancellation);

    private readonly record struct CompletedImportRun(
        ImportJobState State,
        ImportResult Result,
        TimeSpan Elapsed);

    private readonly record struct CompletedImportOutcome(string Status, int? FailedFeatures);
}
