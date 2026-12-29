// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Bim;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin.Scene;

internal sealed class SceneJobCoordinatorDependencies
{
    public required IServiceScopeFactory ScopeFactory { get; init; }
    public required IHostApplicationLifetime Lifetime { get; init; }
    public required SceneJobAdmissionControl Admission { get; init; }
    public required ILogger<SceneJobCoordinator> Logger { get; init; }
    public ISceneJobStore? JobStore { get; init; }
}

internal sealed partial class SceneJobCoordinator : IDisposable
{
    private const int MaxRetainedJobs = 500;
    private static readonly TimeSpan OrphanStaleAfter = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<SceneJobCoordinator> _logger;
    private readonly ISceneJobStore? _jobStore;
    private readonly string _ownerInstanceId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<string, SceneJobEntry> _jobs = new(StringComparer.Ordinal);

    public SceneJobCoordinator(SceneJobCoordinatorDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _scopeFactory = dependencies.ScopeFactory ?? throw new ArgumentNullException(nameof(dependencies));
        _lifetime = dependencies.Lifetime ?? throw new ArgumentNullException(nameof(dependencies));
        _logger = dependencies.Logger ?? throw new ArgumentNullException(nameof(dependencies));
        _jobStore = dependencies.JobStore;
        ArgumentNullException.ThrowIfNull(dependencies.Admission);
        var maxRunningJobs = dependencies.Admission.Budgets.MaxRunningJobs;
        _concurrencyGate = new SemaphoreSlim(maxRunningJobs, maxRunningJobs);
    }

    public SceneJobSnapshot Submit(
        SceneJobLease lease,
        SceneJobSubmission submission,
        Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> work)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentNullException.ThrowIfNull(work);

        var entry = new SceneJobEntry(lease.JobId.ToString("N"), submission, DateTimeOffset.UtcNow)
        {
            SourceReference = lease.SourceReference,
            Schema = SchemaContext.AmbientCurrentSchema,
            OwnerInstanceId = _ownerInstanceId,
        };

        _jobs[entry.JobId] = entry;
        TrimOldTerminalJobs();
        PersistBestEffort(entry);

        SceneJobCoordinatorLog.JobQueued(_logger, entry.JobId, entry.SourceKind, submission.RequestedSceneId ?? "<auto>");

        var snapshot = entry.ToSnapshot();
        var invocation = new SceneJobRunInvocation { Entry = entry, Work = work, Lease = lease };
        RunOutsideTheRequest(() => ExecuteJobAsync(invocation));
        return snapshot;
    }

    private static void RunOutsideTheRequest(Func<Task> job)
    {
        var submitter = Activity.Current;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() =>
            {
                Activity.Current = submitter;
                return job();
            }, CancellationToken.None);
        }
    }

    public SceneJobSnapshot? GetJob(string jobId)
        => !string.IsNullOrWhiteSpace(jobId) && _jobs.TryGetValue(jobId, out var entry)
            ? entry.ToSnapshot()
            : null;

    public async Task<SceneJobSnapshot?> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return null;
        }

        if (_jobs.TryGetValue(jobId, out var local))
        {
            return local.ToSnapshot();
        }

        if (_jobStore is null)
        {
            return null;
        }

        var persisted = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return persisted is null ? null : SceneJobSnapshotMapper.FromRecord(persisted);
    }

    public async Task<IReadOnlyList<SceneJobSnapshot>> ListJobsAsync(
        string? sceneId = null,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, SceneJobSnapshot>(StringComparer.Ordinal);
        if (_jobStore is not null)
        {
            var persisted = await _jobStore.ListAsync(sceneId, status, cancellationToken).ConfigureAwait(false);
            foreach (var record in persisted)
            {
                merged[record.JobId] = SceneJobSnapshotMapper.FromRecord(record);
            }
        }

        foreach (var snapshot in ListJobs(sceneId, status))
        {
            merged[snapshot.JobId] = snapshot;
        }

        var results = merged.Values.ToList();
        results.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return results;
    }

    public Task<SceneJobCancelResult> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Task.FromResult(new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null));
        }

        return _jobs.TryGetValue(jobId, out var entry)
            ? CancelLocalJobAsync(entry, cancellationToken)
            : CancelRemoteJobAsync(jobId, cancellationToken);
    }

    private async Task<SceneJobCancelResult> CancelLocalJobAsync(SceneJobEntry entry, CancellationToken cancellationToken)
    {
        var current = entry.ToSnapshot();
        if (SceneJobSnapshotMapper.TerminalOutcomeFor(current.Status) is { } terminal)
        {
            return new SceneJobCancelResult(terminal, current);
        }

        entry.RequestCancel();
        await PersistAsync(entry, cancellationToken).ConfigureAwait(false);
        if (_jobStore is not null)
        {
            await _jobStore.RequestCancelAsync(entry.JobId, cancellationToken).ConfigureAwait(false);
        }

        return new SceneJobCancelResult(SceneJobCancelOutcome.Cancelled, entry.ToSnapshot());
    }

    private async Task<SceneJobCancelResult> CancelRemoteJobAsync(string jobId, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null);
        }

        var existing = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null);
        }

        if (SceneJobSnapshotMapper.TerminalOutcomeFor(existing.Status) is { } terminal)
        {
            return new SceneJobCancelResult(terminal, SceneJobSnapshotMapper.FromRecord(existing));
        }

        await _jobStore.RequestCancelAsync(jobId, cancellationToken).ConfigureAwait(false);
        var updated = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false) ?? existing;
        return new SceneJobCancelResult(SceneJobCancelOutcome.Cancelled, SceneJobSnapshotMapper.FromRecord(updated));
    }

    public Task<int> RecoverOrphanedJobsAsync(CancellationToken cancellationToken = default)
        => _jobStore is null
            ? Task.FromResult(0)
            : _jobStore.FailOrphanedJobsAsync(_ownerInstanceId, OrphanStaleAfter, cancellationToken);

    public IReadOnlyList<SceneJobSnapshot> ListJobs(string? sceneId = null, string? status = null)
    {
        var results = new List<SceneJobSnapshot>();
        foreach (var entry in _jobs.Values)
        {
            var snapshot = entry.ToSnapshot();
            if ((!string.IsNullOrWhiteSpace(sceneId) && !string.Equals(snapshot.SceneId, sceneId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(status) && !string.Equals(snapshot.Status, status, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            results.Add(snapshot);
        }

        results.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return results;
    }

    public SceneJobLifecycleSummary? GetLatestJobForScene(string sceneId)
    {
        SceneJobSnapshot? latest = null;
        foreach (var entry in _jobs.Values)
        {
            var snapshot = entry.ToSnapshot();
            if (string.Equals(snapshot.SceneId, sceneId, StringComparison.OrdinalIgnoreCase)
                && (latest is null || snapshot.CreatedAt > latest.CreatedAt))
            {
                latest = snapshot;
            }
        }

        return latest is null ? null : SceneJobSnapshotMapper.ToLifecycleSummary(latest);
    }

    public IReadOnlyList<SceneJobLifecycleSummary> GetLatestJobsByScene()
    {
        var byScene = new Dictionary<string, SceneJobSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _jobs.Values)
        {
            var snapshot = entry.ToSnapshot();
            if (!string.IsNullOrWhiteSpace(snapshot.SceneId)
                && (!byScene.TryGetValue(snapshot.SceneId, out var existing) || snapshot.CreatedAt > existing.CreatedAt))
            {
                byScene[snapshot.SceneId] = snapshot;
            }
        }

        return byScene.Values.Select(SceneJobSnapshotMapper.ToLifecycleSummary).ToArray();
    }

    private async Task ExecuteJobAsync(SceneJobRunInvocation invocation)
    {
        var (entry, lease) = (invocation.Entry, invocation.Lease);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping, entry.CancellationToken);
        var token = linkedCts.Token;
        var acquired = false;
        var isRefusedByLimit = false;
        try
        {
            await lease.WaitForSlotAsync(_concurrencyGate, lease.QueueRenewalInterval, token).ConfigureAwait(false);
            acquired = true;
            await RunAcquiredJobAsync(invocation, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            isRefusedByLimit = ex is SceneLimitExceededException;
            await RecordFailureAsync(entry, ex).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseJobAsync(entry, lease, (acquired, isRefusedByLimit, token.IsCancellationRequested)).ConfigureAwait(false);
        }
    }

    private async Task RunAcquiredJobAsync(SceneJobRunInvocation invocation, CancellationToken token)
    {
        var entry = invocation.Entry;
        if (await IsCancelRequestedRemotelyAsync(entry.JobId, token).ConfigureAwait(false))
        {
            entry.MarkCancelled();
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobCancelled(_logger, entry.JobId, entry.SourceKind);
            return;
        }

        entry.MarkRunning();
        await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
        SceneJobCoordinatorLog.JobStarted(_logger, entry.JobId, entry.SourceKind);

        var result = await RunWorkAsync(invocation, token).ConfigureAwait(false);
        entry.MarkSucceeded(result);
        await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
        SceneJobCoordinatorLog.JobCompleted(_logger, entry.JobId, entry.SourceKind, result.SceneId);
    }

    private async Task RecordFailureAsync(SceneJobEntry entry, Exception ex)
    {
        ApplyFailure(entry, ex);
        await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
    }

    private void ApplyFailure(SceneJobEntry entry, Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException:
                entry.MarkCancelled();
                SceneJobCoordinatorLog.JobCancelled(_logger, entry.JobId, entry.SourceKind);
                break;
            case SceneLimitExceededException lex:
                entry.MarkLimitExceeded(lex.Diagnostic);
                SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, lex.Diagnostic.Code, lex.Message);
                break;
            case SceneOutputUnwritableException unwritable:
                entry.MarkFailed(unwritable.Code, unwritable.Message);
                SceneJobCoordinatorLog.JobFailed(_logger, entry.JobId, entry.SourceKind, unwritable);
                break;
            case StagedUploadException or ValidationException or CityGmlFormatException or LasFormatException:
                ApplyRejectedFailure(entry, ex);
                break;
            default:
                entry.MarkFailed("SCENE_JOB_FAILED", "Scene job failed unexpectedly; see server logs for diagnostic detail.");
                SceneJobCoordinatorLog.JobFailed(_logger, entry.JobId, entry.SourceKind, ex);
                break;
        }
    }

    private void ApplyRejectedFailure(SceneJobEntry entry, Exception ex)
    {
        var (code, message) = ex switch
        {
            StagedUploadException upload => (StagedUploadProblems.Describe(upload.Failure).Code, upload.Message),
            ValidationException vex => (ExtractErrorCode(vex.Message, SceneGenerationErrorCodes.OptionsInvalid), vex.Message),
            CityGmlFormatException fex => (fex.Code, $"{fex.Code}: {fex.Message}"),
            LasFormatException lex => (lex.Code, $"{lex.Code}: {lex.Message}"),
            _ => (SceneGenerationErrorCodes.OptionsInvalid, ex.Message),
        };
        entry.MarkFailed(code, message);
        SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, code, message);
    }

    private async Task ReleaseJobAsync(
        SceneJobEntry entry,
        SceneJobLease lease,
        (bool Acquired, bool RefusedByLimit, bool Cancelled) state)
    {
        entry.Dispose();
        try
        {
            if (state.Acquired)
            {
                _concurrencyGate.Release();
            }
        }
        finally
        {
            var unfinishedOutcome = state.Cancelled ? SceneJobOutcome.Cancelled : SceneJobOutcome.Failed;
            await lease.CloseAsync(state.RefusedByLimit ? SceneJobOutcome.LimitExceeded : unfinishedOutcome).ConfigureAwait(false);
        }
    }

    private async Task<SceneJobExecutionResult> RunWorkAsync(SceneJobRunInvocation invocation, CancellationToken token)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<ISchemaContext>() is SchemaContext schema)
        {
            schema.CurrentSchema = invocation.Entry.Schema;
        }

        var budget = scope.ServiceProvider.GetRequiredService<SceneJobBudget>();
        budget.Attach(invocation.Lease);
        SceneJobExecutionResult result;
        try
        {
            result = await invocation.Work(scope.ServiceProvider, token).ConfigureAwait(false);
        }
        finally
        {
            // Coordinator closes invocation.Lease after recording the job's terminal state;
            // detaching prevents scope disposal from releasing or closing it early as Cancelled.
            budget.Detach();
        }
        result = result with { ByteSize = result.ByteSize ?? invocation.Lease.OutputBytes };

        if (scope.ServiceProvider.GetService<OutputCacheInvalidationService>() is { } invalidator)
        {
            try
            {
                await invalidator.InvalidateSceneAsync(result.SceneId, token).ConfigureAwait(false);
            }
            catch (Exception cacheEx) when (cacheEx is not OutOfMemoryException)
            {
                SceneJobCoordinatorLog.CacheInvalidationFailed(_logger, result.SceneId, cacheEx);
            }
        }

        return result;
    }

    private void PersistBestEffort(SceneJobEntry entry)
    {
        if (_jobStore is not null)
        {
            _ = Task.Run(() => PersistAsync(entry, CancellationToken.None), CancellationToken.None);
        }
    }

    private async Task PersistAsync(SceneJobEntry entry, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return;
        }

        try
        {
            await _jobStore.UpsertAsync(entry.ToRecord(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SceneJobCoordinatorLog.PersistFailed(_logger, entry.JobId, ex);
        }
    }

    private async Task<bool> IsCancelRequestedRemotelyAsync(string jobId, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return false;
        }

        try
        {
            return await _jobStore.IsCancelRequestedAsync(jobId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && ex is not OperationCanceledException)
        {
            SceneJobCoordinatorLog.PersistFailed(_logger, jobId, ex);
            return false;
        }
    }

    private void TrimOldTerminalJobs()
    {
        if (_jobs.Count <= MaxRetainedJobs)
        {
            return;
        }

        var terminal = _jobs.Values
            .Select(e => e.ToSnapshot())
            .Where(s => s.Status is SceneJobStatusNames.Succeeded or SceneJobStatusNames.Failed or SceneJobStatusNames.Cancelled)
            .OrderBy(s => s.CreatedAt)
            .Take(_jobs.Count - MaxRetainedJobs)
            .ToArray();

        foreach (var item in terminal)
        {
            _jobs.TryRemove(item.JobId, out _);
        }
    }

    private static string ExtractErrorCode(string message, string fallback)
    {
        var colon = message.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && colon <= 48)
        {
            var candidate = message[..colon].Trim();
            if (candidate.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_'))
            {
                return candidate;
            }
        }

        return fallback;
    }

    public void Dispose() => _concurrencyGate.Dispose();

    internal static partial class SceneJobCoordinatorLog
    {
        [LoggerMessage(EventId = 8510, Level = LogLevel.Information,
            Message = "Scene async job queued: job {JobId}, sourceKind {SourceKind}, scene {SceneId}")]
        public static partial void JobQueued(ILogger logger, string jobId, string sourceKind, string sceneId);

        [LoggerMessage(EventId = 8511, Level = LogLevel.Information,
            Message = "Scene async job started: job {JobId}, sourceKind {SourceKind}")]
        public static partial void JobStarted(ILogger logger, string jobId, string sourceKind);

        [LoggerMessage(EventId = 8512, Level = LogLevel.Information,
            Message = "Scene async job completed: job {JobId}, sourceKind {SourceKind}, scene {SceneId}")]
        public static partial void JobCompleted(ILogger logger, string jobId, string sourceKind, string sceneId);

        [LoggerMessage(EventId = 8513, Level = LogLevel.Warning,
            Message = "Scene async job rejected: job {JobId}, sourceKind {SourceKind}, code {Code}, reason {Reason}")]
        public static partial void JobRejected(ILogger logger, string jobId, string sourceKind, string code, string reason);

        [LoggerMessage(EventId = 8514, Level = LogLevel.Error,
            Message = "Scene async job failed: job {JobId}, sourceKind {SourceKind}")]
        public static partial void JobFailed(ILogger logger, string jobId, string sourceKind, Exception exception);

        [LoggerMessage(EventId = 8515, Level = LogLevel.Warning,
            Message = "Scene async job cancelled: job {JobId}, sourceKind {SourceKind}")]
        public static partial void JobCancelled(ILogger logger, string jobId, string sourceKind);

        [LoggerMessage(EventId = 8516, Level = LogLevel.Warning,
            Message = "Scene async job cache invalidation failed for scene {SceneId}.")]
        public static partial void CacheInvalidationFailed(ILogger logger, string sceneId, Exception exception);

        [LoggerMessage(EventId = 8517, Level = LogLevel.Warning,
            Message = "Scene async job state persistence failed for job {JobId}.")]
        public static partial void PersistFailed(ILogger logger, string jobId, Exception exception);
    }
}
