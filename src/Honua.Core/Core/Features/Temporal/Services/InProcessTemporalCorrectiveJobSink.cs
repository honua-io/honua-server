// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Temporal.Services;

public sealed partial class InProcessTemporalCorrectiveJobSink : ITemporalCorrectiveJobSink, IHostedService
{
    private static readonly TimeSpan ProgressTtl = TimeSpan.FromHours(24);

    private readonly ILogger<InProcessTemporalCorrectiveJobSink> _logger;
    private readonly IUniversalProgressStore? _progressStore;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);

    public InProcessTemporalCorrectiveJobSink(
        ILogger<InProcessTemporalCorrectiveJobSink> logger,
        IUniversalProgressStore? progressStore = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _progressStore = progressStore;
        _lifetime = lifetime;
    }

    public async Task<(string JobId, string Status)> SubmitAsync(
        TemporalCorrectiveJob job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(job.OperationName);
        ArgumentNullException.ThrowIfNull(job.Work);

        var (operationName, serviceId, layerId) = (job.OperationName, job.ServiceId, job.LayerId);
        var jobId = $"temporal-{Guid.NewGuid():N}";
        var queued = TemporalCorrectiveJobProgress.CreateQueued(jobId, job);

        if (_progressStore is not null)
        {
            try
            {
                await _progressStore.SetProgressAsync(jobId, queued, ProgressTtl, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Progress tracking is observability plumbing; a store outage must not block the rollback.
                LogCorrectiveJobProgressWriteFailed(jobId, operationName, ex);
            }
        }

        var shutdownToken = _lifetime?.ApplicationStopping ?? CancellationToken.None;

        var task = Task.Run(
            () => RunCorrectiveJobAsync(jobId, operationName, serviceId, layerId, queued, token => RunAsTenantAsync(job, token), shutdownToken),
            CancellationToken.None);
        TrackInFlight(jobId, task);

        return (jobId, "Queued");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var pending = _inFlight.Values.ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogCorrectiveJobsAbandonedAtShutdown(pending.Count(static task => !task.IsCompleted));
        }
    }

    private void TrackInFlight(string jobId, Task task)
    {
        _inFlight[jobId] = task;
        _ = task.ContinueWith(
            finished => _inFlight.TryRemove(new KeyValuePair<string, Task>(jobId, finished)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task RunAsTenantAsync(TemporalCorrectiveJob job, CancellationToken cancellationToken)
    {
        using var jobTenant = BackgroundJobTenant.Begin(job.TenantId);
        await job.Work(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCorrectiveJobAsync(
        string jobId,
        string operationName,
        string serviceId,
        int layerId,
        TemporalCorrectiveJobProgress queued,
        Func<CancellationToken, Task> work,
        CancellationToken shutdownToken)
    {
        var processing = queued with { Status = OperationStatus.Processing, CurrentPhase = "Running corrective edits" };
        await TryTransitionAsync(jobId, operationName, processing, OperationStatus.Queued).ConfigureAwait(false);

        try
        {
            LogCorrectiveJobStarted(jobId, operationName, serviceId, layerId);
            await work(shutdownToken).ConfigureAwait(false);
            LogCorrectiveJobSucceeded(jobId, operationName);
            await TryTransitionAsync(
                jobId,
                operationName,
                processing with
                {
                    Status = OperationStatus.Completed,
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Completed"
                },
                OperationStatus.Processing).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            LogCorrectiveJobInterrupted(jobId, operationName);
            await TryTransitionAsync(
                jobId,
                operationName,
                processing with
                {
                    Status = OperationStatus.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    ErrorMessage = "The corrective run was interrupted by host shutdown before completing.",
                    CurrentPhase = "Interrupted by shutdown"
                },
                OperationStatus.Processing).ConfigureAwait(false);
        }
        // Intentionally broad: this is the top-level handler for a background corrective job run;
        // any failure from the work delegate must be recorded as a Failed transition rather than
        // crash the job runner.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCorrectiveJobFailed(jobId, operationName, ex);
            await TryTransitionAsync(
                jobId,
                operationName,
                processing with
                {
                    Status = OperationStatus.Failed,
                    CompletedAt = DateTimeOffset.UtcNow,
                    ErrorMessage = DescribeFailure(ex),
                    CurrentPhase = "Failed"
                },
                OperationStatus.Processing).ConfigureAwait(false);
        }
    }

    // Only the temporal exceptions carry text written for callers; any other message may expose internals.
    private static string DescribeFailure(Exception exception)
        => exception is TemporalRollbackIncompleteException or TemporalRollbackNotPermittedException or TemporalValidationException
            ? exception.Message
            : "The corrective run failed.";

    // A terminal state already recorded by another writer is left in place.
    private async Task TryTransitionAsync(
        string jobId,
        string operationName,
        TemporalCorrectiveJobProgress progress,
        OperationStatus expectedStatus)
    {
        if (_progressStore is null)
        {
            return;
        }

        try
        {
            var result = await TryCompareAndSetAsync(jobId, progress, expectedStatus).ConfigureAwait(false);
            if (result.Outcome == ProgressCompareAndSetOutcome.NotFound)
            {
                await _progressStore.SetProgressAsync(jobId, progress, ProgressTtl, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (result.Outcome != ProgressCompareAndSetOutcome.Updated)
            {
                LogCorrectiveJobStatusConflict(jobId, operationName, progress.Status, expectedStatus, result.Outcome);
            }
        }
        // Intentionally broad: this is a best-effort progress write; the corrective job itself must
        // keep running even if the progress store is unavailable or rejects the write.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCorrectiveJobProgressWriteFailed(jobId, operationName, ex);
        }
    }

    private async Task<ProgressCompareAndSetResult> TryCompareAndSetAsync(
        string jobId,
        TemporalCorrectiveJobProgress progress,
        OperationStatus expectedStatus)
    {
        var result = await _progressStore!
            .TrySetProgressAsync(new OperationProgressWrite(jobId, progress, ProgressTtl), expectedStatus, CancellationToken.None)
            .ConfigureAwait(false);

        if (result.Outcome == ProgressCompareAndSetOutcome.StatusMismatch &&
            result.CurrentProgress is { Status: OperationStatus.Queued or OperationStatus.Processing } observed)
        {
            return await _progressStore
                .TrySetProgressAsync(new OperationProgressWrite(jobId, progress, ProgressTtl), observed.Status, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return result;
    }

    [LoggerMessage(12130, LogLevel.Information, "Temporal corrective job {JobId} ({Operation}) started for {ServiceId}/{LayerId}")]
    private partial void LogCorrectiveJobStarted(string jobId, string operation, string serviceId, int layerId);

    [LoggerMessage(12131, LogLevel.Information, "Temporal corrective job {JobId} ({Operation}) succeeded")]
    private partial void LogCorrectiveJobSucceeded(string jobId, string operation);

    [LoggerMessage(12132, LogLevel.Error, "Temporal corrective job {JobId} ({Operation}) failed")]
    private partial void LogCorrectiveJobFailed(string jobId, string operation, Exception exception);

    [LoggerMessage(12133, LogLevel.Warning, "Temporal corrective job {JobId} ({Operation}) was interrupted by host shutdown before completing")]
    private partial void LogCorrectiveJobInterrupted(string jobId, string operation);

    [LoggerMessage(12134, LogLevel.Warning, "Temporal corrective job {JobId} ({Operation}) status transition to {TargetStatus} rejected (expected {ExpectedStatus}, outcome {Outcome}); keeping the recorded state")]
    private partial void LogCorrectiveJobStatusConflict(string jobId, string operation, OperationStatus targetStatus, OperationStatus expectedStatus, ProgressCompareAndSetOutcome outcome);

    [LoggerMessage(12135, LogLevel.Warning, "Temporal corrective job {JobId} ({Operation}) progress write failed; job status may be stale")]
    private partial void LogCorrectiveJobProgressWriteFailed(string jobId, string operation, Exception exception);

    [LoggerMessage(12136, LogLevel.Warning, "Host shutdown deadline reached with {RunningJobCount} temporal corrective job(s) still running; their job status may be stale")]
    private partial void LogCorrectiveJobsAbandonedAtShutdown(int runningJobCount);
}
