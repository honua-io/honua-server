// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Honua.Ai.Protocols.Mcp;

// One poll a second, while this node runs requests or holds streams, finds the sessions removed
// or expired elsewhere and the requests cancelled elsewhere, and ends their local work.
internal sealed partial class McpSessionManager : IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollCancelGrace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DisposeStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRemovalTombstoneTtl = TimeSpan.FromSeconds(30);

    internal TimeSpan PollBudgetDuration { get; init; } = PollBudget;
    internal TimeSpan PollCancelGraceDuration { get; init; } = PollCancelGrace;
    internal TimeSpan DisposeStopTimeoutDuration { get; init; } = DisposeStopTimeout;

    private readonly ConcurrentDictionary<McpRequestLease, byte> _runningRequests = new();
    private readonly Dictionary<string, LinkedListNode<RemovedSessionEntry>> _removedSessions = new(StringComparer.Ordinal);
    private readonly LinkedList<RemovedSessionEntry> _removedSessionOrder = new();
    private readonly object _pollGate = new();
    private readonly CancellationTokenSource _pollLifetime = new();
    private readonly TaskCompletionSource _stopSignalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _pollTask = Task.CompletedTask;
    private bool _polling;
    private bool _stopping;
    private int _disposed;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            using var stopTimeout = new CancellationTokenSource(DisposeStopTimeoutDuration);
            try
            {
                await StopAsync(stopTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopTimeout.IsCancellationRequested)
            {
                // StopAsync already ended all local requests and sessions; bound disposal if a poll is stuck.
            }
        }
        finally
        {
            _pollLifetime.Dispose();
        }
    }

    // The host can stop this service twice at once (WebApplication.RunAsync stops and disposes
    // the host while another caller is still stopping it), so only the first call cancels.
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task polling;
        bool first;
        lock (_capacityGate)
        {
            lock (_pollGate)
            {
                first = !_stopping;
                _stopping = true;
                polling = _pollTask;
            }
        }

        if (first)
        {
            try
            {
                StopAll(_runningRequests.Keys);
                EndSessions(_sessions.Keys.ToArray());
                await _pollLifetime.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                _stopSignalled.TrySetResult();
            }
        }
        else
        {
            await _stopSignalled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await polling.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        var leases = _runningRequests.Keys.ToArray();
        var request = new McpPollRequest(WatchedSessionIds(), leases.Select(static lease => lease.Request).ToArray());
        if (request.SessionIds.Count == 0 && request.Requests.Count == 0)
        {
            return;
        }

        McpPollResult result;
        try
        {
            result = await PollWithinBudgetAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A store that cannot answer must end running work, never silently disable cancellation.
            LogStoreFailure(ex, "request-observe");
            StopAll(leases);
            return;
        }

        EndSessions(result.EndedSessions);
        var ended = result.EndedRequests.ToHashSet();
        StopAll(leases.Where(lease => ended.Contains(lease.Request)));
    }

    private async Task<McpPollResult> PollWithinBudgetAsync(McpPollRequest request, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PollBudgetDuration);
        var polling = PollStoreAsync(request, budget.Token);
        try
        {
            return await polling.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            StopAll(_runningRequests.Keys);
            await budget.CancelAsync().ConfigureAwait(false);
            try
            {
                await polling.WaitAsync(PollCancelGraceDuration, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the store call observes cancellation within the grace window.
            }
            catch (TimeoutException)
            {
                ObserveAbandonedPoll(polling);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogStoreFailure(ex, "poll-cancel-cleanup");
            }

            throw;
        }
    }

    private void ObserveAbandonedPoll(Task<McpPollResult> polling)
    {
        _ = polling.ContinueWith(
            static (completed, state) =>
            {
                if (completed.IsFaulted && completed.Exception is { } fault)
                {
                    ((McpSessionManager)state!).LogStoreFailure(fault.GetBaseException(), "abandoned-poll");
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task<McpPollResult> PollStoreAsync(McpPollRequest request, CancellationToken cancellationToken)
        => _store is not null ? _store.PollAsync(request, cancellationToken) : PollLocalRequestsAsync(request, cancellationToken);

    private async Task<McpPollResult> PollLocalRequestsAsync(McpPollRequest request, CancellationToken cancellationToken)
        => new([], await McpRequestPoll.ReadEachAsync(RequestStore, request.Requests, cancellationToken).ConfigureAwait(false));

    // Only a shared store can remove a session behind this node's back.
    private string[] WatchedSessionIds()
        => _store is null
            ? []
            : _sessions.Where(static pair => pair.Value.Watched).Select(static pair => pair.Key).ToArray();

    private void EndSessions(IEnumerable<string> sessionIds)
    {
        foreach (var sessionId in sessionIds)
        {
            // Remembered even when not adopted yet: a read already in flight could otherwise install it.
            RememberRemoval(sessionId);
            try
            {
                Terminate(sessionId);
            }
            catch (AggregateException ex)
            {
                LogStoreFailure(ex, "session-end-callback");
            }
        }
    }

    private static void StopAll(IEnumerable<McpRequestLease> leases)
    {
        foreach (var lease in leases)
        {
            lease.Stop();
        }
    }

    public IDisposable AcquireSessionWatch(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return new SessionWatch(null);
        }

        Interlocked.Increment(ref session.WatchCount);
        if (_store is not null)
        {
            EnsurePolling();
        }

        return new SessionWatch(session);
    }

    private sealed class SessionWatch(McpSession? session) : IDisposable
    {
        private McpSession? _session = session;

        public void Dispose()
        {
            var watched = Interlocked.Exchange(ref _session, null);
            if (watched is not null)
            {
                Interlocked.Decrement(ref watched.WatchCount);
            }
        }
    }

    private void WatchRequest(McpRequestLease lease)
    {
        lock (_pollGate)
        {
            if (!_stopping)
            {
                _runningRequests.TryAdd(lease, 0);
                EnsurePolling();
                return;
            }
        }

        lease.Stop();
    }

    private void UnwatchRequest(McpRequestLease lease) => _runningRequests.TryRemove(lease, out _);

    private void EnsurePolling()
    {
        lock (_pollGate)
        {
            if (_polling || _stopping)
            {
                return;
            }

            _polling = true;
            _pollTask = Task.Run(PollWhileWatchedAsync);
        }
    }

    private async Task PollWhileWatchedAsync()
    {
        while (KeepPolling())
        {
            try
            {
                await Task.Delay(McpRequestBounds.PollInterval, _timeProvider, _pollLifetime.Token).ConfigureAwait(false);
                await PollOnceAsync(_pollLifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_pollLifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogStoreFailure(ex, "poll");
            }
        }
    }

    // Decided under the gate so a watch added while the loop stops starts a new loop.
    private bool KeepPolling()
    {
        lock (_pollGate)
        {
            _polling = !_stopping && (!_runningRequests.IsEmpty || (_store is not null && _sessions.Values.Any(static session => session.Watched)));
            return _polling;
        }
    }

    private TimeSpan RemovalTombstoneTtl =>
        _idleTimeout < MaxRemovalTombstoneTtl ? _idleTimeout : MaxRemovalTombstoneTtl;

    internal int RemovedSessionCount
    {
        get
        {
            lock (_capacityGate)
            {
                return _removedSessions.Count;
            }
        }
    }

    private void RememberRemoval(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var cutoff = now - RemovalTombstoneTtl;
        lock (_capacityGate)
        {
            EvictExpiredRemovals(cutoff);

            if (_removedSessions.TryGetValue(sessionId, out var existing))
            {
                _removedSessionOrder.Remove(existing);
                existing.Value = new RemovedSessionEntry(sessionId, now);
                _removedSessionOrder.AddLast(existing);
                return;
            }

            while (_removedSessions.Count >= _maxSessions && _removedSessionOrder.First is { } oldest)
            {
                _removedSessionOrder.RemoveFirst();
                _removedSessions.Remove(oldest.Value.SessionId);
            }

            var node = _removedSessionOrder.AddLast(new RemovedSessionEntry(sessionId, now));
            _removedSessions[sessionId] = node;
        }
    }

    // Caller holds _capacityGate.
    private void EvictExpiredRemovals(DateTimeOffset cutoff)
    {
        while (_removedSessionOrder.First is { } oldest && oldest.Value.RemovedAt < cutoff)
        {
            _removedSessionOrder.RemoveFirst();
            _removedSessions.Remove(oldest.Value.SessionId);
        }
    }

    // Caller holds _capacityGate.
    private bool WasRemoved(string sessionId, DateTimeOffset now)
    {
        if (!_removedSessions.TryGetValue(sessionId, out var node))
        {
            return false;
        }

        if (node.Value.RemovedAt < now - RemovalTombstoneTtl)
        {
            _removedSessionOrder.Remove(node);
            _removedSessions.Remove(sessionId);
            return false;
        }

        return true;
    }

    private readonly record struct RemovedSessionEntry(string SessionId, DateTimeOffset RemovedAt);
}
