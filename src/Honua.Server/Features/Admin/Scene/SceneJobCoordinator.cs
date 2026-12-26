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
using Honua.Scene;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin.Scene;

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

    public SceneJobCoordinator(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        SceneJobAdmissionControl admission,
        ILogger<SceneJobCoordinator> logger,
        ISceneJobStore? jobStore = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _jobStore = jobStore;
        ArgumentNullException.ThrowIfNull(admission);
        var maxRunningJobs = admission.Budgets.MaxRunningJobs;
        _concurrencyGate = new SemaphoreSlim(maxRunningJobs, maxRunningJobs);
    }

    // Takes over the lease and closes it when the job ends, whether or not the job ever ran.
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
        RunOutsideTheRequest(() => ExecuteJobAsync(entry, work, lease));
        return snapshot;
    }

    // The job outlives the request, so it must not see the request's ambient state, such as its HttpContext. It keeps the trace, and the schema recorded in its entry.
    private static void RunOutsideTheRequest(Func<Task> job)
    {
        var submitter = Activity.Current;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(
                () =>
                {
                    Activity.Current = submitter;
                    return job();
                },
                CancellationToken.None);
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
        return persisted is null ? null : ToSnapshot(persisted);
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
                merged[record.JobId] = ToSnapshot(record);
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

    public async Task<SceneJobCancelResult> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null);
        }

        if (_jobs.TryGetValue(jobId, out var entry))
        {
            var current = entry.ToSnapshot();
            if (current.Status == SceneJobStatusNames.Cancelled)
            {
                return new SceneJobCancelResult(SceneJobCancelOutcome.AlreadyCancelled, current);
            }

            if (current.Status is SceneJobStatusNames.Succeeded or SceneJobStatusNames.Failed)
            {
                return new SceneJobCancelResult(SceneJobCancelOutcome.AlreadyTerminal, current);
            }

            entry.RequestCancel();
            await PersistAsync(entry, cancellationToken).ConfigureAwait(false);
            if (_jobStore is not null)
            {
                await _jobStore.RequestCancelAsync(jobId, cancellationToken).ConfigureAwait(false);
            }

            return new SceneJobCancelResult(SceneJobCancelOutcome.Cancelled, entry.ToSnapshot());
        }

        if (_jobStore is null)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null);
        }

        var existing = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.NotFound, null);
        }

        if (existing.Status == SceneJobStatusNames.Cancelled)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.AlreadyCancelled, ToSnapshot(existing));
        }

        if (existing.Status is SceneJobStatusNames.Succeeded or SceneJobStatusNames.Failed)
        {
            return new SceneJobCancelResult(SceneJobCancelOutcome.AlreadyTerminal, ToSnapshot(existing));
        }

        await _jobStore.RequestCancelAsync(jobId, cancellationToken).ConfigureAwait(false);
        var updated = await _jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false) ?? existing;
        return new SceneJobCancelResult(SceneJobCancelOutcome.Cancelled, ToSnapshot(updated));
    }

    public async Task<int> RecoverOrphanedJobsAsync(CancellationToken cancellationToken = default)
    {
        if (_jobStore is null)
        {
            return 0;
        }

        return await _jobStore.FailOrphanedJobsAsync(_ownerInstanceId, OrphanStaleAfter, cancellationToken)
            .ConfigureAwait(false);
    }

    public IReadOnlyList<SceneJobSnapshot> ListJobs(string? sceneId = null, string? status = null)
    {
        var results = new List<SceneJobSnapshot>();
        foreach (var entry in _jobs.Values)
        {
            var snapshot = entry.ToSnapshot();
            if (!string.IsNullOrWhiteSpace(sceneId)
                && !string.Equals(snapshot.SceneId, sceneId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(status)
                && !string.Equals(snapshot.Status, status, StringComparison.OrdinalIgnoreCase))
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
            if (!string.Equals(snapshot.SceneId, sceneId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (latest is null || snapshot.CreatedAt > latest.CreatedAt)
            {
                latest = snapshot;
            }
        }

        return latest is null
            ? null
            : new SceneJobLifecycleSummary(
                latest.JobId,
                latest.SourceKind,
                latest.Status,
                latest.SceneId,
                latest.DisplayName,
                latest.ByteSize,
                latest.FileCount,
                latest.Warnings,
                latest.CreatedAt,
                latest.CompletedAt);
    }

    public IReadOnlyList<SceneJobLifecycleSummary> GetLatestJobsByScene()
    {
        var byScene = new Dictionary<string, SceneJobSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _jobs.Values)
        {
            var snapshot = entry.ToSnapshot();
            if (string.IsNullOrWhiteSpace(snapshot.SceneId))
            {
                continue;
            }

            if (!byScene.TryGetValue(snapshot.SceneId, out var existing) || snapshot.CreatedAt > existing.CreatedAt)
            {
                byScene[snapshot.SceneId] = snapshot;
            }
        }

        return byScene.Values
            .Select(s => new SceneJobLifecycleSummary(
                s.JobId,
                s.SourceKind,
                s.Status,
                s.SceneId,
                s.DisplayName,
                s.ByteSize,
                s.FileCount,
                s.Warnings,
                s.CreatedAt,
                s.CompletedAt))
            .ToArray();
    }

    private async Task ExecuteJobAsync(
        SceneJobEntry entry,
        Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> work,
        SceneJobLease lease)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping, entry.CancellationToken);
        var token = linkedCts.Token;
        var acquired = false;
        var isRefusedByLimit = false;
        try
        {
            await lease.WaitForSlotAsync(_concurrencyGate, lease.QueueRenewalInterval, token).ConfigureAwait(false);
            acquired = true;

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

            var result = await RunWorkAsync(entry, work, lease, token).ConfigureAwait(false);
            entry.MarkSucceeded(result);
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobCompleted(_logger, entry.JobId, entry.SourceKind, result.SceneId);
        }
        catch (OperationCanceledException)
        {
            entry.MarkCancelled();
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobCancelled(_logger, entry.JobId, entry.SourceKind);
        }
        catch (SceneLimitExceededException lex)
        {
            isRefusedByLimit = true;
            entry.MarkLimitExceeded(lex.Diagnostic);
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, lex.Diagnostic.Code, lex.Message);
        }
        catch (StagedUploadException upload)
        {
            var code = StagedUploadProblems.Describe(upload.Failure).Code;
            entry.MarkFailed(code, upload.Message);
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, code, upload.Message);
        }
        catch (ValidationException vex)
        {
            var code = ExtractErrorCode(vex.Message, SceneGenerationErrorCodes.OptionsInvalid);
            entry.MarkFailed(code, vex.Message);
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, code, vex.Message);
        }
        catch (CityGmlFormatException fex)
        {
            entry.MarkFailed(fex.Code, $"{fex.Code}: {fex.Message}");
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, fex.Code, fex.Message);
        }
        catch (LasFormatException lex)
        {
            entry.MarkFailed(lex.Code, $"{lex.Code}: {lex.Message}");
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobRejected(_logger, entry.JobId, entry.SourceKind, lex.Code, lex.Message);
        }
        catch (SceneOutputUnwritableException ex)
        {
            entry.MarkFailed(ex.Code, ex.Message);
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobFailed(_logger, entry.JobId, entry.SourceKind, ex);
        }
        // Top-level background job boundary: log and record a sanitized failure message without leaking internals.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            entry.MarkFailed("SCENE_JOB_FAILED", "Scene job failed unexpectedly; see server logs for diagnostic detail.");
            await PersistAsync(entry, CancellationToken.None).ConfigureAwait(false);
            SceneJobCoordinatorLog.JobFailed(_logger, entry.JobId, entry.SourceKind, ex);
        }
        finally
        {
            entry.Dispose();
            try
            {
                if (acquired)
                {
                    _concurrencyGate.Release();
                }
            }
            finally
            {
                var unfinishedOutcome = token.IsCancellationRequested ? SceneJobOutcome.Cancelled : SceneJobOutcome.Failed;
                await lease.CloseAsync(isRefusedByLimit ? SceneJobOutcome.LimitExceeded : unfinishedOutcome).ConfigureAwait(false);
            }
        }
    }

    private async Task<SceneJobExecutionResult> RunWorkAsync(
        SceneJobEntry entry,
        Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> work,
        SceneJobLease lease,
        CancellationToken token)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Services read the schema when they are resolved.
        if (scope.ServiceProvider.GetService<ISchemaContext>() is SchemaContext schema)
        {
            schema.CurrentSchema = entry.Schema;
        }

        scope.ServiceProvider.GetRequiredService<SceneJobBudget>().Attach(lease);
        var result = await work(scope.ServiceProvider, token).ConfigureAwait(false);
        result = result with { ByteSize = result.ByteSize ?? lease.OutputBytes };

        var invalidator = scope.ServiceProvider.GetService<OutputCacheInvalidationService>();
        if (invalidator is not null)
        {
            try
            {
                await invalidator.InvalidateSceneAsync(result.SceneId, token).ConfigureAwait(false);
            }
            // Best-effort cache invalidation must not mark a completed publish job as failed.
            catch (Exception cacheEx) when (cacheEx is not OutOfMemoryException)
            {
                SceneJobCoordinatorLog.CacheInvalidationFailed(_logger, result.SceneId, cacheEx);
            }
        }

        return result;
    }

    private void PersistBestEffort(SceneJobEntry entry)
    {
        if (_jobStore is null)
        {
            return;
        }

        _ = Task.Run(() => PersistAsync(entry, CancellationToken.None), CancellationToken.None);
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
        // Persistence is best-effort for in-flight status transitions so transient DB blips do not abort a publish.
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

    private static SceneJobSnapshot ToSnapshot(SceneJobRecord record)
    {
        string? tilesetUrl = null;
        string? i3sUrl = null;
        if (record.Status == SceneJobStatusNames.Succeeded && !string.IsNullOrWhiteSpace(record.SceneId))
        {
            tilesetUrl = SceneUrls.AbsoluteTilesetUrl(record.BaseUrl, record.SceneId);
            i3sUrl = string.Concat(record.BaseUrl, "/rest/services/", Uri.EscapeDataString(record.SceneId), "/SceneServer");
        }

        return new SceneJobSnapshot
        {
            JobId = record.JobId,
            SourceKind = record.SourceKind,
            Status = record.Status,
            SceneId = record.SceneId,
            DisplayName = record.DisplayName,
            SourceReference = record.SourceReference,
            StatusUrl = $"/api/v1/admin/scenes/jobs/{record.JobId}",
            TilesetUrl = tilesetUrl,
            I3sUrl = i3sUrl,
            TileCount = record.TileCount,
            FileCount = record.FileCount,
            ByteSize = record.ByteSize,
            Warnings = record.Warnings.ToArray(),
            ErrorCode = record.ErrorCode,
            ErrorMessage = record.ErrorMessage,
            Limit = record.Limit,
            CreatedAt = record.CreatedAt,
            StartedAt = record.StartedAt,
            CompletedAt = record.CompletedAt,
        };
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

    private sealed class SceneJobEntry : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private bool _cancelRequested;
        private bool _disposed;
        private string _status = SceneJobStatusNames.Queued;
        private string? _sceneId;
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _completedAt;
        private int? _tileCount;
        private int? _fileCount;
        private long? _byteSize;
        private string[] _warnings = [];
        private string? _errorCode;
        private string? _errorMessage;
        private SceneLimitDiagnostic? _limit;

        public SceneJobEntry(
            string jobId,
            SceneJobSubmission submission,
            DateTimeOffset createdAt)
        {
            JobId = jobId;
            SourceKind = submission.SourceKind.ToWireValue();
            _sceneId = submission.RequestedSceneId;
            DisplayName = submission.DisplayName;
            BaseUrl = submission.BaseUrl.TrimEnd('/');
            CreatedAt = createdAt;
        }

        public string JobId { get; }
        public string SourceKind { get; }
        public string? DisplayName { get; }
        public string BaseUrl { get; }
        public string? SourceReference { get; init; }
        public string? Schema { get; init; }
        public string? OwnerInstanceId { get; init; }
        public DateTimeOffset CreatedAt { get; }
        public CancellationToken CancellationToken => _cancellation.Token;

        public void RequestCancel()
        {
            lock (_gate)
            {
                _cancelRequested = true;
                if (_status == SceneJobStatusNames.Queued)
                {
                    _status = SceneJobStatusNames.Cancelled;
                    _completedAt = DateTimeOffset.UtcNow;
                }

                if (!_disposed)
                {
                    _cancellation.Cancel();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _cancellation.Dispose();
            }
        }

        public SceneJobRecord ToRecord()
        {
            lock (_gate)
            {
                return new SceneJobRecord
                {
                    JobId = JobId,
                    SourceKind = SourceKind,
                    Status = _status,
                    SceneId = _sceneId,
                    DisplayName = DisplayName,
                    SourceReference = SourceReference,
                    BaseUrl = BaseUrl,
                    SchemaName = Schema,
                    OwnerInstanceId = OwnerInstanceId,
                    TileCount = _tileCount,
                    FileCount = _fileCount,
                    ByteSize = _byteSize,
                    Warnings = _warnings.ToArray(),
                    ErrorCode = _errorCode,
                    ErrorMessage = _errorMessage,
                    Limit = _limit,
                    CancelRequested = _cancelRequested,
                    CreatedAt = CreatedAt,
                    StartedAt = _startedAt,
                    CompletedAt = _completedAt,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
            }
        }

        public void MarkRunning()
        {
            lock (_gate)
            {
                _status = SceneJobStatusNames.Running;
                _startedAt = DateTimeOffset.UtcNow;
            }
        }

        public void MarkSucceeded(SceneJobExecutionResult result)
        {
            lock (_gate)
            {
                _status = SceneJobStatusNames.Succeeded;
                _sceneId = result.SceneId;
                _tileCount = result.TileCount;
                _fileCount = result.FileCount;
                _byteSize = result.ByteSize;
                _warnings = result.Warnings.ToArray();
                _completedAt = DateTimeOffset.UtcNow;
            }
        }

        public void MarkFailed(string errorCode, string errorMessage)
        {
            lock (_gate)
            {
                _status = SceneJobStatusNames.Failed;
                _errorCode = errorCode;
                _errorMessage = errorMessage;
                _completedAt = DateTimeOffset.UtcNow;
            }
        }

        public void MarkLimitExceeded(SceneLimitDiagnostic limit)
        {
            lock (_gate)
            {
                _limit = limit;
                MarkFailed(limit.Code, limit.Message);
            }
        }

        public void MarkCancelled()
        {
            lock (_gate)
            {
                _status = SceneJobStatusNames.Cancelled;
                _completedAt = DateTimeOffset.UtcNow;
            }
        }

        public SceneJobSnapshot ToSnapshot()
        {
            lock (_gate)
            {
                string? tilesetUrl = null;
                string? i3sUrl = null;
                if (_status == SceneJobStatusNames.Succeeded && !string.IsNullOrWhiteSpace(_sceneId))
                {
                    tilesetUrl = SceneUrls.AbsoluteTilesetUrl(BaseUrl, _sceneId);
                    i3sUrl = string.Concat(BaseUrl, "/rest/services/", Uri.EscapeDataString(_sceneId), "/SceneServer");
                }

                return new SceneJobSnapshot
                {
                    JobId = JobId,
                    SourceKind = SourceKind,
                    Status = _status,
                    SceneId = _sceneId,
                    DisplayName = DisplayName,
                    SourceReference = SourceReference,
                    StatusUrl = $"/api/v1/admin/scenes/jobs/{JobId}",
                    TilesetUrl = tilesetUrl,
                    I3sUrl = i3sUrl,
                    TileCount = _tileCount,
                    FileCount = _fileCount,
                    ByteSize = _byteSize,
                    Warnings = _warnings,
                    ErrorCode = _errorCode,
                    ErrorMessage = _errorMessage,
                    Limit = _limit,
                    CreatedAt = CreatedAt,
                    StartedAt = _startedAt,
                    CompletedAt = _completedAt,
                };
            }
        }
    }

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

internal enum SceneJobCancelOutcome
{
    NotFound,
    Cancelled,
    AlreadyCancelled,
    AlreadyTerminal,
}

internal sealed record SceneJobCancelResult(SceneJobCancelOutcome Outcome, SceneJobSnapshot? Job);

internal sealed class SceneJobRecoveryHostedService(
    SceneJobCoordinator coordinator,
    ILogger<SceneJobRecoveryHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await coordinator.RecoverOrphanedJobsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            SceneJobCoordinator.SceneJobCoordinatorLog.PersistFailed(logger, "<recovery>", ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed record SceneJobSubmission
{
    public required SceneSourceKind SourceKind { get; init; }

    public required string? RequestedSceneId { get; init; }

    public required string? DisplayName { get; init; }

    public required string BaseUrl { get; init; }
}

internal sealed record SceneJobExecutionResult(
    string SceneId,
    int? TileCount,
    int? FileCount,
    long? ByteSize,
    IReadOnlyList<string> Warnings);

internal sealed record SceneJobSnapshot
{
    public required string JobId { get; init; }

    public required string SourceKind { get; init; }

    public required string Status { get; init; }

    public required string? SceneId { get; init; }

    public required string? DisplayName { get; init; }

    public required string? SourceReference { get; init; }

    public required string StatusUrl { get; init; }

    public required string? TilesetUrl { get; init; }

    public required string? I3sUrl { get; init; }

    public required int? TileCount { get; init; }

    public required int? FileCount { get; init; }

    public required long? ByteSize { get; init; }

    public required string[] Warnings { get; init; }

    public required string? ErrorCode { get; init; }

    public required string? ErrorMessage { get; init; }

    public required SceneLimitDiagnostic? Limit { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset? StartedAt { get; init; }

    public required DateTimeOffset? CompletedAt { get; init; }
}
