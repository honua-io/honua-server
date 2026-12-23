// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.ControlPlane.Remediation;

internal sealed class AutoRemediationBudgetTracker
{
    private const int MaxCompletedSnapshots = 4096;
    private static readonly TimeSpan LifetimeRetention = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _completedSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TargetAttemptState> _targetAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlightTargets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlightSnapshots = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _windowActions = new();
    private int _inFlightCount;

    public BudgetReservationAttempt TryReserve(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            Prune(request);
            var denial = CheckUnlocked(request);
            if (denial is not null)
            {
                return new BudgetReservationAttempt(denial, null);
            }

            _inFlightTargets.Add(request.TargetId);
            _inFlightSnapshots.Add(request.SnapshotKey);
            _inFlightCount++;
            return new BudgetReservationAttempt(null, new AutoRemediationBudgetReservation(this, request));
        }
    }

    internal readonly record struct BudgetReservationAttempt(
        string? DenialReason,
        AutoRemediationBudgetReservation? Reservation);

    private string? CheckUnlocked(AutoRemediationBudgetRequest request)
    {
        if (_inFlightTargets.Contains(request.TargetId))
        {
            return "target-action-in-flight";
        }

        if (_inFlightSnapshots.Contains(request.SnapshotKey))
        {
            return "snapshot-action-in-flight";
        }

        if (_completedSnapshots.ContainsKey(request.SnapshotKey))
        {
            return "already-acted-for-snapshot";
        }

        if (CountTargetAttempts(request) >= request.MaxPerTarget)
        {
            return "target-retry-limit-reached";
        }

        return _windowActions.Count + _inFlightCount >= request.MaxPerWindow
            ? "window-rate-limit-reached"
            : null;
    }

    private int RecordSuccess(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            Prune(request);
            TrackCompletedSnapshot(request.SnapshotKey, request.Now);
            return RecordAttemptUnlocked(request);
        }
    }

    private int RecordFailure(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            Prune(request);
            return RecordAttemptUnlocked(request);
        }
    }

    private void ReleaseReservation(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            _inFlightTargets.Remove(request.TargetId);
            _inFlightSnapshots.Remove(request.SnapshotKey);
            _inFlightCount--;
        }
    }

    private int RecordAttemptUnlocked(AutoRemediationBudgetRequest request)
    {
        if (!_targetAttempts.TryGetValue(request.TargetId, out var state))
        {
            state = new TargetAttemptState();
            _targetAttempts[request.TargetId] = state;
        }

        state.Timestamps.Enqueue(request.Now);
        state.LastAttemptAt = request.Now;
        _windowActions.Enqueue(request.Now);
        return state.Timestamps.Count;
    }

    private int CountTargetAttempts(AutoRemediationBudgetRequest request)
        => _targetAttempts.TryGetValue(request.TargetId, out var state) ? state.Timestamps.Count : 0;

    private void TrackCompletedSnapshot(string snapshotKey, DateTimeOffset now)
    {
        if (!_completedSnapshots.ContainsKey(snapshotKey) && _completedSnapshots.Count >= MaxCompletedSnapshots)
        {
            var oldest = _completedSnapshots.MinBy(static pair => pair.Value);
            _completedSnapshots.Remove(oldest.Key);
        }

        _completedSnapshots[snapshotKey] = now;
    }

    private void Prune(AutoRemediationBudgetRequest request)
    {
        var windowCutoff = request.Now - request.Window;
        var retentionCutoff = request.Now - (request.ResetTargetAttemptsPerWindow
            ? request.Window
            : MaxSpan(request.Window, LifetimeRetention));

        while (_windowActions.Count > 0 && _windowActions.Peek() <= windowCutoff)
        {
            _windowActions.Dequeue();
        }

        foreach (var key in _completedSnapshots.Where(pair => pair.Value <= retentionCutoff).Select(static pair => pair.Key).ToArray())
        {
            _completedSnapshots.Remove(key);
        }

        var targetCutoff = request.ResetTargetAttemptsPerWindow ? windowCutoff : retentionCutoff;
        foreach (var (targetId, state) in _targetAttempts.ToArray())
        {
            while (state.Timestamps.Count > 0 && state.Timestamps.Peek() <= targetCutoff)
            {
                state.Timestamps.Dequeue();
            }

            if (state.Timestamps.Count == 0 || state.LastAttemptAt <= retentionCutoff)
            {
                _targetAttempts.Remove(targetId);
            }
        }
    }

    private static TimeSpan MaxSpan(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    private sealed class TargetAttemptState
    {
        public Queue<DateTimeOffset> Timestamps { get; } = new();
        public DateTimeOffset LastAttemptAt { get; set; }
    }

    internal sealed class AutoRemediationBudgetReservation(
        AutoRemediationBudgetTracker tracker,
        AutoRemediationBudgetRequest request) : IDisposable
    {
        private int _released;

        public int RecordSuccess()
        {
            var attempt = tracker.RecordSuccess(request);
            Dispose();
            return attempt;
        }

        public int RecordFailure()
        {
            var attempt = tracker.RecordFailure(request);
            Dispose();
            return attempt;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                tracker.ReleaseReservation(request);
            }
        }
    }
}
