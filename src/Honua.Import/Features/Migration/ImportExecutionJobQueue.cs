// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Migration;

// What a queued import kind stores on its execution job and how a stale progress document reads
// once the job has ended.
internal sealed record ImportExecutionJobKindSpec<TRequest, TProgress>(
    ExecutionJobKind Kind,
    JsonTypeInfo<TRequest> RequestJsonTypeInfo,
    JsonTypeInfo<TProgress> ProgressJsonTypeInfo,
    Func<TProgress, bool> IsTerminal,
    Func<TProgress, ExecutionJobRecord, TProgress> ProjectEndedJob,
    Func<TProgress, TProgress, bool>? AllowTerminalReplacement = null)
    where TRequest : class
    where TProgress : class, IOperationProgress;

internal sealed record ImportExecutionSubmission<TRequest, TProgress>
    where TRequest : class
    where TProgress : class
{
    public required string JobId { get; init; }
    public required TRequest Request { get; init; }
    public required TProgress InitialProgress { get; init; }
    public required string WorkloadName { get; init; }

    // The tenant that accepted the submission; recorded on the durable job as its owner.
    public string? TenantId { get; init; }
}

internal sealed class ImportExecutionJobQueue<TRequest, TProgress>
    where TRequest : class
    where TProgress : class, IOperationProgress
{
    internal const string RequestParameter = "honua.import.request";
    internal const string DurableQueueUnavailableMessage = "Queued imports require durable background job storage to be configured.";
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    // The job worker's local queue; the same backend id and target kind every serving-node job uses.
    private const string LocalBackend = "local";
    private const int CancellationAttempts = 3;

    private readonly ImportExecutionJobKindSpec<TRequest, TProgress> _spec;
    private readonly IUniversalProgressStore _universalProgressStore;
    private readonly IDistributedProgressStore<TProgress> _innerProgressStore;
    private readonly IExecutionJobStore? _jobStore;
    private readonly IJobQueue? _jobQueue;
    private readonly ILogger _logger;

    public ImportExecutionJobQueue(
        ImportExecutionJobKindSpec<TRequest, TProgress> spec,
        IDistributedProgressStore<TProgress> progressStore,
        IUniversalProgressStore universalProgressStore,
        IExecutionJobStore? jobStore,
        IJobQueue? jobQueue,
        ILogger logger)
    {
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _innerProgressStore = progressStore ?? throw new ArgumentNullException(nameof(progressStore));
        _jobStore = jobStore;
        _jobQueue = jobQueue;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _universalProgressStore = universalProgressStore ?? throw new ArgumentNullException(nameof(universalProgressStore));
        ProgressStore = new EndedJobProgressStore(this, progressStore);
    }

    public IDistributedProgressStore<TProgress> ProgressStore { get; }

    internal IDistributedProgressStore<TProgress> ProgressStoreForAttempt(ExecutionJobRecord job)
        => _jobStore is not null && job.ClaimedBy is not null
            ? new EndedJobProgressStore(this, _innerProgressStore,
                new ProgressExecutionFence(job.ClaimedBy, job.AttemptCount))
            : ProgressStore;

    public async Task SubmitAsync(
        ImportExecutionSubmission<TRequest, TProgress> submission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var (jobId, request, initialProgress) = (submission.JobId, submission.Request, submission.InitialProgress);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(initialProgress);
        if (_jobStore is null || _jobQueue is null)
        {
            throw new InvalidOperationException(DurableQueueUnavailableMessage);
        }

        // The immutable request and initial status share the execution record's atomic insert.
        // A retry with the same id must never reset progress written by a running worker.
        var created = await _jobStore.TryCreateAsync(CreateRecord(submission), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (created)
        {
            await SeedProgressAsync(jobId, initialProgress).ConfigureAwait(false);
        }
        else
        {
            ImportExecutionJobQueueLog.JobAlreadyExists(_logger, jobId);
        }

        await EnqueueAsync(_jobQueue, jobId, CancellationToken.None).ConfigureAwait(false);
    }

    // Operation-level reads and cancellation look in the progress store, so a queued import must be
    // there before a worker claims it. The write only fills an absent snapshot; if it fails, the
    // import reader still recovers the initial progress from the record.
    private async Task SeedProgressAsync(string jobId, TProgress initialProgress)
    {
        try
        {
            await _universalProgressStore.TryReplaceProgressAsync(
                new OperationProgressWrite(jobId, initialProgress, Retention), null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportExecutionJobQueueLog.ProgressSeedDeferred(_logger, jobId, ex);
        }
    }

    public TRequest? ReadRequest(ExecutionJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Spec.Kind != _spec.Kind || !job.Spec.Parameters.TryGetValue(RequestParameter, out var json) || string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, _spec.RequestJsonTypeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task RequestCancellationAsync(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (_jobStore is null)
        {
            return;
        }

        for (var attempt = 0; attempt < CancellationAttempts; attempt++)
        {
            var job = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is null || job.Spec.Kind != _spec.Kind || job.Status.IsTerminal() || job.CancellationRequestedAt.HasValue)
            {
                return;
            }

            var claimed = !string.IsNullOrEmpty(job.ClaimedBy);
            var updated = RequestOrCompleteCancellation(job);
            if (await _jobStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (!claimed && updated.Status.IsTerminal() && _jobQueue is not null)
                {
                    await _jobQueue.RemoveAsync(jobId, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
        }

        ImportExecutionJobQueueLog.CancellationNotRecorded(_logger, jobId);
        throw new InvalidOperationException("Import cancellation conflicted with concurrent updates. Retry the cancellation.");
    }

    private static ExecutionJobRecord RequestOrCompleteCancellation(ExecutionJobRecord job)
    {
        var now = DateTimeOffset.UtcNow;
        return !string.IsNullOrEmpty(job.ClaimedBy) ||
            (job.Spec.Kind == ExecutionJobKind.GeoservicesImport && job.AttemptCount > 0)
            ? job with { CancellationRequestedAt = now, UpdatedAt = now, CurrentPhase = "Cancelling" }
            : job with
            {
                Status = ExecutionJobStatus.Cancelled,
                CancellationRequestedAt = now,
                UpdatedAt = now,
                CompletedAt = now,
                CurrentPhase = "Cancelled"
            };
    }

    // The record is durable, so the import is accepted: the next reconciliation sweep queues a
    // local job whose enqueue was lost.
    private async Task EnqueueAsync(IJobQueue queue, string jobId, CancellationToken cancellationToken)
    {
        try
        {
            await queue.EnqueueAsync(jobId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportExecutionJobQueueLog.EnqueueDeferredToDispatchRepair(_logger, jobId, ex);
        }
    }

    private ExecutionJobRecord CreateRecord(ImportExecutionSubmission<TRequest, TProgress> submission)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = submission.JobId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Queued",
            // A large layer or a whole GeoServer catalog can outlast the one-hour default.
            TimeoutPolicy = JobTimeoutPolicy.LongRunning,
            Audit = new OperationAuditInfo { TenantId = submission.TenantId },
            Spec = new ExecutionJobSpec
            {
                Kind = _spec.Kind,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = LocalBackend,
                WorkloadName = submission.WorkloadName,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [RequestParameter] = JsonSerializer.Serialize(submission.Request, _spec.RequestJsonTypeInfo),
                    ["honua.import.initialProgress"] = JsonSerializer.Serialize(submission.InitialProgress, _spec.ProgressJsonTypeInfo)
                }
            }
        };
    }

    private async Task<TProgress?> ReadProgressAsync(IDistributedProgressStore<TProgress> inner, string jobId, CancellationToken cancellationToken)
    {
        var progress = await inner.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
        var job = await ReadMatchingJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return progress;
        }

        // A late license failure is authoritative even when execution already committed data.
        var licenseExpired = job.Status == ExecutionJobStatus.Failed && job.ErrorMessage == "license expired";
        if (progress is not null && _spec.IsTerminal(progress) && !licenseExpired)
        {
            return progress;
        }

        if (job.Status.IsTerminal())
        {
            // The worker may have persisted final progress after our first read, before ending the job.
            var latest = await inner.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (latest is not null && _spec.IsTerminal(latest) && !licenseExpired)
            {
                return latest;
            }

            // A successful outcome cannot be reconstructed from a working or expired snapshot.
            if (job.Status == ExecutionJobStatus.Succeeded)
            {
                return null;
            }

            progress = latest ?? progress;
        }

        progress ??= await RecoverInitialProgressAsync(job, cancellationToken).ConfigureAwait(false);

        return progress is not null && job.Status.IsTerminal()
            ? _spec.ProjectEndedJob(progress, job)
            : progress;
    }

    private async Task<ExecutionJobRecord?> ReadMatchingJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = _jobStore is null
            ? null
            : await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return job?.Spec.Kind == _spec.Kind ? job : null;
    }

    private async Task<TProgress?> RecoverInitialProgressAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        if (!job.Spec.Parameters.TryGetValue("honua.import.initialProgress", out var json))
        {
            return null;
        }

        var progress = JsonSerializer.Deserialize(json, _spec.ProgressJsonTypeInfo);
        if (progress is not null && !job.Status.IsTerminal())
        {
            // Snapshot comparison prevents a late reader from resetting a running worker.
            var seeded = await _universalProgressStore.TryReplaceProgressAsync(
                new OperationProgressWrite(job.OperationId, progress, Retention), null, cancellationToken).ConfigureAwait(false);
            return seeded.CurrentProgress as TProgress ?? progress;
        }

        return progress;
    }

    private sealed class EndedJobProgressStore(
        ImportExecutionJobQueue<TRequest, TProgress> owner,
        IDistributedProgressStore<TProgress> inner,
        ProgressExecutionFence? executionFence = null) : IDistributedProgressStore<TProgress>
    {
        public async Task SetProgressAsync(string jobId, TProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            const int maxReplaceAttempts = 16;

            // A late worker report must not undo cancellation or another terminal result.
            // Compare the whole snapshot so reports in the same phase cannot overwrite a cancel.
            var current = await inner.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; attempt < maxReplaceAttempts &&
                 (current is null || !owner._spec.IsTerminal(current) ||
                  owner._spec.AllowTerminalReplacement?.Invoke(current, progress) == true); attempt++)
            {
                var result = await owner._universalProgressStore.TryReplaceProgressAsync(
                    new OperationProgressWrite(jobId, progress, ttl) { ExecutionFence = executionFence }, current, cancellationToken).ConfigureAwait(false);
                if (result.Outcome is ProgressCompareAndSetOutcome.Updated or ProgressCompareAndSetOutcome.LeaseLost)
                {
                    return;
                }

                if (result.Outcome != ProgressCompareAndSetOutcome.StatusMismatch)
                {
                    return;
                }

                current = result.CurrentProgress as TProgress ??
                    await inner.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (current is null || !owner._spec.IsTerminal(current) ||
                owner._spec.AllowTerminalReplacement?.Invoke(current, progress) == true)
            {
                ImportExecutionJobQueueLog.ProgressReplaceConflict(owner._logger, jobId);
            }
        }

        public Task<TProgress?> GetProgressAsync(string jobId, CancellationToken cancellationToken = default)
            => owner.ReadProgressAsync(inner, jobId, cancellationToken);

        public Task DeleteProgressAsync(string jobId, CancellationToken cancellationToken = default)
            => inner.DeleteProgressAsync(jobId, cancellationToken);

        public async Task<IReadOnlyList<string>> GetActiveJobIdsAsync(CancellationToken cancellationToken = default)
        {
            var indexed = await inner.GetActiveJobIdsAsync(cancellationToken).ConfigureAwait(false);
            if (owner._jobStore is null)
            {
                return indexed;
            }

            var jobs = await owner._jobStore.ListActiveAsync(owner._spec.Kind, cancellationToken: cancellationToken).ConfigureAwait(false);
            return indexed.Concat(jobs.Select(job => job.OperationId)).Distinct(StringComparer.Ordinal).ToArray();
        }
    }
}

internal static partial class ImportExecutionJobQueueLog
{
    [LoggerMessage(7600, LogLevel.Warning, "Import job {JobId} was accepted but not queued; dispatch repair will queue it")]
    public static partial void EnqueueDeferredToDispatchRepair(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(7601, LogLevel.Information, "Import job {JobId} already exists; it was queued again")]
    public static partial void JobAlreadyExists(ILogger logger, string jobId);

    [LoggerMessage(7602, LogLevel.Warning, "Cancellation of import job {JobId} was not recorded after repeated conflicts")]
    public static partial void CancellationNotRecorded(ILogger logger, string jobId);

    [LoggerMessage(7603, LogLevel.Warning, "Import job {JobId} was accepted but its progress was not seeded; the first import read will seed it")]
    public static partial void ProgressSeedDeferred(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(7604, LogLevel.Warning, "Progress update for import job {JobId} stopped after repeated conflicts")]
    public static partial void ProgressReplaceConflict(ILogger logger, string jobId);
}
