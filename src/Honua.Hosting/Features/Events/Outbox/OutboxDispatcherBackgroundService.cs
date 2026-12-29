// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Events.Outbox;

internal sealed partial class OutboxDispatcherBackgroundService : BackgroundService, IOutboxHealth
{
    private readonly IServiceProvider _services;
    private readonly IOutboxCapabilityProvider _capability;
    private readonly OutboxDispatcherOptions _options;
    private readonly OutboxMetrics _metrics;
    private readonly ILogger<OutboxDispatcherBackgroundService> _logger;
    private readonly string _nodeId;
    private readonly IdlePollPacer _pacer;
    private bool _lastPassFailed;

    private DateTimeOffset _lastRecoveryAt = DateTimeOffset.MinValue;
    private OutboxHealthSnapshot _health = new();
    private int _running;

    private sealed record OutboxHealthSnapshot
    {
        public DateTimeOffset? LastDispatchAt { get; init; }
        public OutboxBacklogMetrics? LastBacklog { get; init; }
        // Per-kind storage poll timestamps keep each path's pending-failure status
        // independent so a later backlog read cannot mask a failing claim or recovery path.
        public DateTimeOffset? LastClaimPollSuccessAt { get; init; }
        public DateTimeOffset? LastClaimPollFailureAt { get; init; }
        public DateTimeOffset? LastRecoveryPollSuccessAt { get; init; }
        public DateTimeOffset? LastRecoveryPollFailureAt { get; init; }
        public DateTimeOffset? LastBacklogPollSuccessAt { get; init; }
        public DateTimeOffset? LastBacklogPollFailureAt { get; init; }
    }

    private void UpdateHealth(Func<OutboxHealthSnapshot, OutboxHealthSnapshot> update)
    {
        while (true)
        {
            var current = Volatile.Read(ref _health);
            var next = update(current);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _health, next, current), current))
            {
                return;
            }
        }
    }

    public OutboxDispatcherBackgroundService(
        IServiceProvider services,
        IOutboxCapabilityProvider capability,
        IOptions<OutboxDispatcherOptions> options,
        OutboxMetrics metrics,
        ILogger<OutboxDispatcherBackgroundService> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _capability = capability ?? throw new ArgumentNullException(nameof(capability));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _nodeId = $"{Environment.MachineName}:{Environment.ProcessId}";
        // Empty passes back off from IdlePollIntervalMs to MaxIdlePollIntervalMs. An outbox row written by this
        // process wakes the loop; rows from other processes wait at most the idle cap.
        _pacer = new IdlePollPacer(
            services.GetService<PollWakeSignal<IFeatureChangeOutboxRepository>>(),
            TimeSpan.FromMilliseconds(Math.Max(1, _options.IdlePollIntervalMs)),
            TimeSpan.FromMilliseconds(Math.Max(_options.MaxIdlePollIntervalMs, Math.Max(1, _options.IdlePollIntervalMs))));
    }

    public bool IsDispatcherRunning => Volatile.Read(ref _running) == 1;
    public DateTimeOffset? LastDispatchAt => Volatile.Read(ref _health).LastDispatchAt;
    public OutboxBacklogMetrics? LastBacklog => Volatile.Read(ref _health).LastBacklog;

    public DateTimeOffset? LastClaimPollSuccessAt => Volatile.Read(ref _health).LastClaimPollSuccessAt;
    public DateTimeOffset? LastClaimPollFailureAt => Volatile.Read(ref _health).LastClaimPollFailureAt;
    public DateTimeOffset? LastRecoveryPollSuccessAt => Volatile.Read(ref _health).LastRecoveryPollSuccessAt;
    public DateTimeOffset? LastRecoveryPollFailureAt => Volatile.Read(ref _health).LastRecoveryPollFailureAt;
    public DateTimeOffset? LastBacklogPollSuccessAt => Volatile.Read(ref _health).LastBacklogPollSuccessAt;
    public DateTimeOffset? LastBacklogPollFailureAt => Volatile.Read(ref _health).LastBacklogPollFailureAt;

    public bool IsStoragePollFailing
    {
        get
        {
            var health = Volatile.Read(ref _health);
            return IsKindFailing(health.LastClaimPollFailureAt, health.LastClaimPollSuccessAt)
                || IsKindFailing(health.LastRecoveryPollFailureAt, health.LastRecoveryPollSuccessAt)
                || IsKindFailing(health.LastBacklogPollFailureAt, health.LastBacklogPollSuccessAt);
        }
    }

    public DateTimeOffset? LastSuccessfulPollAt
    {
        get
        {
            var health = Volatile.Read(ref _health);
            return Latest(health.LastClaimPollSuccessAt, health.LastRecoveryPollSuccessAt, health.LastBacklogPollSuccessAt);
        }
    }

    public DateTimeOffset? LastStorageFailureAt
    {
        get
        {
            var health = Volatile.Read(ref _health);
            return Latest(health.LastClaimPollFailureAt, health.LastRecoveryPollFailureAt, health.LastBacklogPollFailureAt);
        }
    }

    private static bool IsKindFailing(DateTimeOffset? failureAt, DateTimeOffset? successAt)
    {
        if (failureAt is null)
        {
            return false;
        }

        return successAt is null || failureAt.Value > successAt.Value;
    }

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b, DateTimeOffset? c)
    {
        DateTimeOffset? best = null;
        if (a is { } av && (best is null || av > best.Value)) best = av;
        if (b is { } bv && (best is null || bv > best.Value)) best = bv;
        if (c is { } cv && (best is null || cv > best.Value)) best = cv;
        return best;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_capability.SupportsTransactionalOutbox)
        {
            Log.DispatcherSkippedNoCapability(_logger, _capability.CapabilityLimitationDescription ?? "Provider does not support transactional outbox.");
            return;
        }

        Volatile.Write(ref _running, 1);
        Log.DispatcherStarted(_logger, _nodeId);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                _pacer.BeginPoll();
                var dispatched = await ExecuteOnceAsync(stoppingToken).ConfigureAwait(false);
                if (dispatched > 0)
                {
                    _pacer.ResetIdleInterval();
                }
                else
                {
                    try
                    {
                        await WaitForNextPassAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            Log.DispatcherStopped(_logger, _nodeId);
        }
    }

    // A failed pass, or one that left rows to retry, keeps the short interval; an empty pass backs off.
    private Task WaitForNextPassAsync(CancellationToken cancellationToken)
        => _lastPassFailed ? _pacer.WaitAfterWorkAsync(cancellationToken) : _pacer.WaitIdleAsync(cancellationToken);

    internal async Task<int> ExecuteOnceAsync(CancellationToken cancellationToken)
    {
        _lastPassFailed = false;
        await using var scope = _services.CreateAsyncScope();
        IFeatureChangeOutboxRepository? repository;
        try
        {
            repository = scope.ServiceProvider.GetService<IFeatureChangeOutboxRepository>();
        }
        // Intentional: this is one pass of a recurring background dispatch loop; a DI
        // resolution failure must not kill the host — record the failure timestamp for the
        // readiness probe and let the next scheduled pass retry.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RepositoryResolutionFailed(_logger, ex);
            var failedAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastClaimPollFailureAt = failedAt });
            _lastPassFailed = true;
            return 0;
        }

        if (repository is null)
        {
            return 0;
        }

        var publisher = scope.ServiceProvider.GetRequiredService<IFeatureChangeEventPublisher>();

        await MaybeRecoverExpiredClaimsAsync(repository, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<FeatureChangeOutboxEntry> claimed;
        try
        {
            claimed = await repository.ClaimPendingAsync(
                _nodeId,
                _options.BatchSize,
                TimeSpan.FromSeconds(_options.ClaimTtlSeconds),
                cancellationToken).ConfigureAwait(false);
            var succeededAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastClaimPollSuccessAt = succeededAt });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ClaimFailed(_logger, ex);
            var failedAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastClaimPollFailureAt = failedAt });
            _lastPassFailed = true;
            // Still try to refresh the backlog snapshot so health reflects the latest
            // state if backlog reads still work. The backlog success does not clear
            // the pending claim-poll failure because each kind tracks its own
            // timestamps; the readiness probe surfaces the still-failing claim path
            // even when the backlog read succeeded after it.
            await UpdateBacklogAsync(repository, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var dispatched = 0;
        foreach (var entry in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryDispatchAsync(repository, publisher, entry, cancellationToken).ConfigureAwait(false))
            {
                dispatched++;
            }
        }

        // Rows that failed or lost their claim are retried on the short interval, not after an idle back-off.
        _lastPassFailed = dispatched < claimed.Count;
        await UpdateBacklogAsync(repository, cancellationToken).ConfigureAwait(false);
        return dispatched;
    }

    private async Task<bool> TryDispatchAsync(
        IFeatureChangeOutboxRepository repository,
        IFeatureChangeEventPublisher publisher,
        FeatureChangeOutboxEntry entry,
        CancellationToken cancellationToken)
    {
        // ClaimPendingAsync stamps claim_node_id on the returned entry; the dispatcher
        // must thread that token back into terminal updates so a row whose lease was
        // recovered by another worker is never overwritten by this one.
        var ownerNodeId = entry.ClaimNodeId ?? _nodeId;

        FeatureChangeEventRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(
                entry.EventPayload,
                FeatureChangeEventsJsonContext.Default.FeatureChangeEventRequest);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Payload corruption is permanent — mark as failed and let the retry budget burn out
            // so the dead-letter health check surfaces the row for operator review.
            Log.PayloadDecodeFailed(_logger, entry.OutboxId, ex);
            var outcome = await SafeMarkFailedAsync(repository, entry.OutboxId, ownerNodeId, entry.RetryCount, "Outbox payload decode failed.", cancellationToken).ConfigureAwait(false);
            RecordTerminalOutcomeMetric(outcome);
            return false;
        }

        if (request is null)
        {
            var outcome = await SafeMarkFailedAsync(repository, entry.OutboxId, ownerNodeId, entry.RetryCount, "Outbox payload deserialized to null.", cancellationToken).ConfigureAwait(false);
            RecordTerminalOutcomeMetric(outcome);
            return false;
        }

        try
        {
            // Strict publish: a failed durable append throws, so the outbox row stays
            // claimed/failed and is re-dispatched on the next pass.
            await publisher.PublishStrictAsync(request, cancellationToken).ConfigureAwait(false);
            var marked = await repository.MarkDispatchedAsync(entry.OutboxId, ownerNodeId, cancellationToken).ConfigureAwait(false);
            if (!marked)
            {
                // The lease was recovered (or reclaimed) before our update landed. Do not
                // count this as a dispatch — the new owner will publish again and update
                // the row's terminal state itself. Telemetry surfaces the recovered claim
                // so operators can correlate with dispatcher pauses.
                Log.StaleClaimAfterDispatch(_logger, entry.OutboxId, ownerNodeId);
                return false;
            }

            var dispatchedAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastDispatchAt = dispatchedAt });
            _metrics.RecordDispatched();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Allow the row's claim TTL to expire so another worker (or this one on the next pass)
            // can re-claim the row without us having to make a writable call during shutdown.
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DispatchFailed(_logger, entry.OutboxId, entry.RetryCount + 1, ex);
            var outcome = await SafeMarkFailedAsync(repository, entry.OutboxId, ownerNodeId, entry.RetryCount, BuildSafeError(ex), cancellationToken).ConfigureAwait(false);
            // Counter source-of-truth is the terminal outcome of MarkFailedAsync, not a
            // pre-call prediction: a stale-claim outcome must not double-count with the
            // new owner's eventual terminal record, and an Errored outcome leaves the row
            // unchanged for the next pass to retry.
            RecordTerminalOutcomeMetric(outcome);
            return false;
        }
    }

    private enum MarkFailedOutcome
    {
        Failed,
        DeadLettered,
        StaleClaim,
        Errored,
    }

    private async Task<MarkFailedOutcome> SafeMarkFailedAsync(
        IFeatureChangeOutboxRepository repository,
        Guid outboxId,
        string ownerNodeId,
        int currentRetryCount,
        string error,
        CancellationToken cancellationToken)
    {
        try
        {
            var marked = await repository.MarkFailedAsync(outboxId, ownerNodeId, error, _options.MaxRetries, cancellationToken).ConfigureAwait(false);
            if (!marked)
            {
                // Stale claim — another worker now owns this row's lifecycle. Skip the
                // bookkeeping silently rather than retrying so we do not race the new owner.
                Log.StaleClaimAfterFailure(_logger, outboxId, ownerNodeId);
                return MarkFailedOutcome.StaleClaim;
            }

            // Mirror the repository's CASE expression: retry_count + 1 >= max_retries
            // transitions the row to dead_lettered. Computing this from the inputs the
            // repository has already validated avoids a second round trip while keeping
            // the outcome aligned with the persisted terminal state.
            return currentRetryCount + 1 >= _options.MaxRetries
                ? MarkFailedOutcome.DeadLettered
                : MarkFailedOutcome.Failed;
        }
        // Intentional: this is a best-effort terminal-state update for an already-failed
        // dispatch; a further failure here must not throw out of the dispatch loop — the
        // row remains claimed and a later pass or claim-recovery retries it.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.MarkFailedErrored(_logger, outboxId, ex);
            return MarkFailedOutcome.Errored;
        }
    }

    private void RecordTerminalOutcomeMetric(MarkFailedOutcome outcome)
    {
        switch (outcome)
        {
            case MarkFailedOutcome.Failed:
                _metrics.RecordFailed();
                break;
            case MarkFailedOutcome.DeadLettered:
                _metrics.RecordDeadLettered();
                break;
                // StaleClaim and Errored: the row's terminal state belongs elsewhere
                // (a different node, or a future pass), so this dispatcher must not
                // count it. The eventual owner records its own outcome.
        }
    }

    private async Task MaybeRecoverExpiredClaimsAsync(IFeatureChangeOutboxRepository repository, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastRecoveryAt < TimeSpan.FromSeconds(_options.RecoveryIntervalSeconds))
        {
            return;
        }

        try
        {
            var recovered = await repository.RecoverExpiredClaimsAsync(cancellationToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                _metrics.RecordRecoveredClaims(recovered);
                Log.ClaimsRecovered(_logger, recovered);
            }
            var recoveredAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastRecoveryPollSuccessAt = recoveredAt });
        }
        // Intentional: claim recovery is a periodic housekeeping step within the dispatch
        // loop; a failure must not stop dispatch of already-claimed rows — record the
        // failure timestamp and let the next scheduled recovery interval retry.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RecoveryFailed(_logger, ex);
            var failedAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastRecoveryPollFailureAt = failedAt });
        }
        finally
        {
            _lastRecoveryAt = now;
        }
    }

    private async Task UpdateBacklogAsync(IFeatureChangeOutboxRepository repository, CancellationToken cancellationToken)
    {
        try
        {
            var backlog = await repository.GetBacklogMetricsAsync(cancellationToken).ConfigureAwait(false);
            var polledAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastBacklog = backlog, LastBacklogPollSuccessAt = polledAt });
            _metrics.RecordBacklog(backlog.PendingCount, backlog.DeadLetteredCount, backlog.OldestPendingAgeSeconds);
        }
        // Intentional: backlog metrics are diagnostics, not the dispatch critical path; a
        // query failure must not stop the dispatcher — record the failure timestamp for
        // the readiness probe and let the next pass retry.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.BacklogQueryFailed(_logger, ex);
            var failedAt = DateTimeOffset.UtcNow;
            UpdateHealth(state => state with { LastBacklogPollFailureAt = failedAt });
        }
    }

    private static string BuildSafeError(Exception ex)
    {
        // Avoid leaking nested exception details (stack frames, SQL state, connection strings).
        var message = ex.GetType().Name + ": " + ex.Message;
        return message.Length > 1024 ? message[..1024] : message;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9300, Level = LogLevel.Information, Message = "Outbox dispatcher started on node {NodeId}.")]
        public static partial void DispatcherStarted(ILogger logger, string nodeId);

        [LoggerMessage(EventId = 9301, Level = LogLevel.Information, Message = "Outbox dispatcher stopped on node {NodeId}.")]
        public static partial void DispatcherStopped(ILogger logger, string nodeId);

        [LoggerMessage(EventId = 9302, Level = LogLevel.Information, Message = "Outbox dispatcher disabled: {Reason}")]
        public static partial void DispatcherSkippedNoCapability(ILogger logger, string reason);

        [LoggerMessage(EventId = 9303, Level = LogLevel.Warning, Message = "Outbox claim pass failed.")]
        public static partial void ClaimFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9304, Level = LogLevel.Warning, Message = "Outbox dispatch failed for row {OutboxId} (attempt {Attempt}).")]
        public static partial void DispatchFailed(ILogger logger, Guid outboxId, int attempt, Exception exception);

        [LoggerMessage(EventId = 9305, Level = LogLevel.Warning, Message = "Outbox payload could not be decoded for row {OutboxId}.")]
        public static partial void PayloadDecodeFailed(ILogger logger, Guid outboxId, Exception exception);

        [LoggerMessage(EventId = 9306, Level = LogLevel.Warning, Message = "Outbox MarkFailed call errored for row {OutboxId}.")]
        public static partial void MarkFailedErrored(ILogger logger, Guid outboxId, Exception exception);

        [LoggerMessage(EventId = 9307, Level = LogLevel.Information, Message = "Outbox claim recovery reset {Count} expired leases.")]
        public static partial void ClaimsRecovered(ILogger logger, int count);

        [LoggerMessage(EventId = 9308, Level = LogLevel.Warning, Message = "Outbox claim recovery failed.")]
        public static partial void RecoveryFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9309, Level = LogLevel.Debug, Message = "Outbox backlog query failed.")]
        public static partial void BacklogQueryFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9310, Level = LogLevel.Information, Message = "Outbox row {OutboxId} no longer owned by node {OwnerNodeId} when marking dispatched; another worker will re-publish.")]
        public static partial void StaleClaimAfterDispatch(ILogger logger, Guid outboxId, string ownerNodeId);

        [LoggerMessage(EventId = 9311, Level = LogLevel.Information, Message = "Outbox row {OutboxId} no longer owned by node {OwnerNodeId} when recording failure; new owner will record terminal state.")]
        public static partial void StaleClaimAfterFailure(ILogger logger, Guid outboxId, string ownerNodeId);

        [LoggerMessage(EventId = 9312, Level = LogLevel.Warning, Message = "Outbox repository could not be resolved; dispatcher pass skipped.")]
        public static partial void RepositoryResolutionFailed(ILogger logger, Exception exception);
    }
}
