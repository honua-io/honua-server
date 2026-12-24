// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal sealed class QueryConcurrencyGate : IDisposable, IRuntimeTunableAdmissionGate
{
    // Lowest admission target a runtime tune request may set. Independent of the
    // adaptive floor (_minLimit) so an ops action can lower admission below the
    // adaptive minimum to relieve database pressure.
    private const int TunableFloor = 1;

    // A runtime tune lasts this long, then the configured limits apply again.
    internal static readonly TimeSpan TunedLimitDuration = TimeSpan.FromMinutes(15);

    // Trailing window over which acquisition timeouts are counted for the pressure signal. A
    // windowed count reflects a current exhaustion episode instead of a lifetime-monotonic total that,
    // once incremented, would keep the finding latched forever.
    private static readonly TimeSpan AcquisitionTimeoutWindow = TimeSpan.FromSeconds(60);

    // While new arrivals wait, every third slot at the latest goes to one of them.
    internal const int MaxReturnersPerArrival = 2;

    private readonly object _sync = new();
    private readonly LinkedList<QueuedWaiter> _arrivals = new();
    private readonly LinkedList<QueuedWaiter> _returners = new();
    private int _returnersSinceArrival;
    private readonly Queue<long> _acquisitionTimeouts = new();
    private readonly long _acquisitionTimeoutWindowTicks;
    private readonly TimeProvider _timeProvider;
    private readonly long _timestampFrequency;
    private readonly TimeSpan _acquisitionTimeout;
    private readonly bool _adaptiveEnabled;
    private readonly int _minLimit;
    private readonly int _maxLimit;
    private readonly double _targetDurationMs;
    private readonly long _updateIntervalTicks;
    private readonly long _tunedLimitDurationTicks;
    private int _targetLimit;
    private long _tunedLimitExpiresAt;
    private int _untunedTargetLimit;
    private int _inFlight;
    private long _lastAdjustmentTimestamp;
    private double _durationEwmaMs;
    private double _queueWaitEwmaMs;
    private bool _hasQueueWaitSample;
    private long _adjustmentCount;
    private int _lastAdjustmentDirection;
    private bool _disposed;

    public QueryConcurrencyGate(ConnectionLimits limits, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timestampFrequency = Math.Max(1, _timeProvider.TimestampFrequency);
        _acquisitionTimeoutWindowTicks = (long)(AcquisitionTimeoutWindow.TotalSeconds * _timestampFrequency);
        _tunedLimitDurationTicks = (long)(TunedLimitDuration.TotalSeconds * _timestampFrequency);

        var configuredPoolCeiling = limits.MaxConnectionPoolSize > 0
            ? limits.MaxConnectionPoolSize
            : limits.MaxConcurrentQueries;

        _adaptiveEnabled = limits.AdaptiveConcurrencyEnabled;
        var hardCeiling = Math.Max(1, Math.Min(limits.MaxConcurrentQueries, configuredPoolCeiling));
        _maxLimit = _adaptiveEnabled && limits.AdaptiveConcurrencyMaxQueries > 0
            ? Clamp(limits.AdaptiveConcurrencyMaxQueries, 1, hardCeiling)
            : hardCeiling;
        _minLimit = _adaptiveEnabled
            ? Clamp(limits.AdaptiveConcurrencyMinQueries, 1, _maxLimit)
            : _maxLimit;
        _targetLimit = _adaptiveEnabled && limits.AdaptiveConcurrencyInitialQueries > 0
            ? Clamp(limits.AdaptiveConcurrencyInitialQueries, _minLimit, _maxLimit)
            : _maxLimit;
        _targetDurationMs = Math.Max(1, limits.AdaptiveConcurrencyTargetDurationMs);
        _updateIntervalTicks = MillisecondsToTimestampTicks(limits.AdaptiveConcurrencyUpdateIntervalMs, _timestampFrequency);
        _lastAdjustmentTimestamp = _timeProvider.GetTimestamp();
        _acquisitionTimeout = TimeSpan.FromSeconds(limits.ConnectionAcquisitionTimeoutSeconds);
    }

    public int AcquisitionTimeoutSeconds => (int)Math.Max(1, Math.Ceiling(_acquisitionTimeout.TotalSeconds));

    public Task<bool> WaitAsync(CancellationToken cancellationToken)
        => WaitAsync(GateQueuePosition.Back, cancellationToken);

    public async Task<bool> WaitAsync(GateQueuePosition position, CancellationToken cancellationToken)
    {
        LinkedListNode<QueuedWaiter> waiter;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RestoreExpiredTuneLocked();

            if (QueuedWaiterCountLocked == 0 && _inFlight < _targetLimit)
            {
                // An immediate admission waited zero: averaging it in lets the queue-wait EWMA
                // fall once queueing stops, instead of holding the last burst's wait forever.
                RecordQueueWaitLocked(waitMs: 0);
                _inFlight++;
                return true;
            }

            var queue = position == GateQueuePosition.AheadOfArrivals ? _returners : _arrivals;
            waiter = queue.AddLast(new QueuedWaiter(
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                _timeProvider.GetTimestamp()));
        }

        var admission = waiter.Value.Completion.Task;
        try
        {
            return await admission.WaitAsync(_acquisitionTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (TryExpireWaiter(waiter))
            {
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (TryCancelWaiterLocked(waiter, cancellationToken))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
        }

        // Admission or disposal already removed this waiter. Preserve that outcome.
        return await admission.ConfigureAwait(false);
    }

    public void Release(int count = 1)
    {
        ReleaseCore(count, leaseDuration: null);
    }

    public void Release(TimeSpan leaseDuration)
    {
        ReleaseCore(1, leaseDuration);
    }

    internal void SetTargetLimit(int targetLimit)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetTargetLimitLocked(targetLimit);
            DrainWaitersLocked();
        }
    }

    public int CurrentLimit
    {
        get
        {
            lock (_sync)
            {
                RestoreExpiredTuneLocked();
                return _targetLimit;
            }
        }
    }

    public int MaxLimit => _maxLimit;

    public int MinLimit => TunableFloor;

    public TimeSpan TuneDuration => TunedLimitDuration;

    public bool TrySetLimit(int limit, out string? error)
    {
        var max = _maxLimit;
        if (limit < TunableFloor || limit > max)
        {
            error = $"Admission limit {limit} is outside the permitted range [{TunableFloor}, {max}].";
            return false;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetTunedLimitLocked(limit);
            DrainWaitersLocked();
        }

        error = null;
        return true;
    }

    public int AvailableSlots
    {
        get
        {
            lock (_sync)
            {
                RestoreExpiredTuneLocked();
                return Math.Max(0, _targetLimit - _inFlight);
            }
        }
    }

    public DatabaseAdmissionPressure GetPressure()
    {
        lock (_sync)
        {
            RestoreExpiredTuneLocked();
            return new DatabaseAdmissionPressure(
                _inFlight,
                _targetLimit,
                QueuedWaiterCountLocked,
                _queueWaitEwmaMs,
                CountAcquisitionTimeoutsInWindowLocked());
        }
    }

    private bool TryExpireWaiter(LinkedListNode<QueuedWaiter> waiter)
    {
        lock (_sync)
        {
            if (!TryCancelWaiterLocked(waiter, CancellationToken.None))
            {
                return false;
            }

            _acquisitionTimeouts.Enqueue(_timeProvider.GetTimestamp());
            _ = CountAcquisitionTimeoutsInWindowLocked();
            return true;
        }
    }

    private bool TryCancelWaiterLocked(LinkedListNode<QueuedWaiter> waiter, CancellationToken cancellationToken)
    {
        // Removing the node under this lock gives one path exclusive ownership of completion.
        if (waiter.List is not { } queue)
        {
            return false;
        }

        // Adaptive decisions use the queue depth before the next release drains it.
        queue.Remove(waiter);
        waiter.Value.Completion.SetCanceled(cancellationToken);
        return true;
    }

    private int QueuedWaiterCountLocked => _returners.Count + _arrivals.Count;

    private long CountAcquisitionTimeoutsInWindowLocked()
    {
        var cutoff = _timeProvider.GetTimestamp() - _acquisitionTimeoutWindowTicks;
        while (_acquisitionTimeouts.Count > 0 && _acquisitionTimeouts.Peek() < cutoff)
        {
            _acquisitionTimeouts.Dequeue();
        }

        return _acquisitionTimeouts.Count;
    }

    internal QueryConcurrencyGateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            RestoreExpiredTuneLocked();
            return new QueryConcurrencyGateSnapshot(
                _adaptiveEnabled,
                _targetLimit,
                _minLimit,
                _maxLimit,
                _inFlight,
                Math.Max(0, _targetLimit - _inFlight),
                QueuedWaiterCountLocked,
                _targetDurationMs,
                _durationEwmaMs,
                _queueWaitEwmaMs,
                _adjustmentCount,
                FormatAdjustmentDirection(_lastAdjustmentDirection));
        }
    }

    public void Dispose()
    {
        QueuedWaiter[] waiters;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            waiters = [.. _returners, .. _arrivals];
            _returners.Clear();
            _arrivals.Clear();
        }

        foreach (var waiter in waiters)
        {
            waiter.Completion.TrySetException(new ObjectDisposedException(nameof(QueryConcurrencyGate)));
        }
    }

    private void ReleaseCore(int count, TimeSpan? leaseDuration)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            RestoreExpiredTuneLocked();
            var wasSaturated = _inFlight >= _targetLimit;
            _inFlight = Math.Max(0, _inFlight - count);

            if (leaseDuration.HasValue)
            {
                AdjustLimitLocked(leaseDuration.Value, wasSaturated);
            }

            DrainWaitersLocked();
        }
    }

    private void AdjustLimitLocked(TimeSpan leaseDuration, bool wasSaturated)
    {
        if (!_adaptiveEnabled)
        {
            return;
        }

        var durationMs = Math.Max(0, leaseDuration.TotalMilliseconds);
        _durationEwmaMs = _durationEwmaMs <= 0
            ? durationMs
            : (_durationEwmaMs * 0.8) + (durationMs * 0.2);

        var now = _timeProvider.GetTimestamp();
        if (_updateIntervalTicks > 0 && now - _lastAdjustmentTimestamp < _updateIntervalTicks)
        {
            return;
        }

        _lastAdjustmentTimestamp = now;

        var highWatermark = _targetDurationMs * 1.25;
        var queuePressureWatermark = _targetDurationMs * 0.5;
        var severeHighWatermark = _targetDurationMs * 3.0;
        var queuedWaiters = QueuedWaiterCountLocked;
        var queuePressureDominates = queuedWaiters >= _targetLimit || _queueWaitEwmaMs > queuePressureWatermark;
        var databaseLeaseIsSevere = _durationEwmaMs > severeHighWatermark;
        if (_durationEwmaMs > highWatermark &&
            _targetLimit > _minLimit &&
            (!queuePressureDominates || databaseLeaseIsSevere))
        {
            SetTargetLimitLocked(Math.Max(_minLimit, (int)Math.Floor(_targetLimit * 0.85)));
            return;
        }

        var lowWatermark = _targetDurationMs * 0.75;
        if (wasSaturated && _durationEwmaMs < lowWatermark && _targetLimit < _maxLimit)
        {
            SetTargetLimitLocked(_targetLimit + Math.Max(1, (int)Math.Sqrt(_targetLimit)));
        }
    }

    // Applies a runtime-tuned target, clamped to [TunableFloor, _maxLimit]. Unlike
    // SetTargetLimitLocked this can drop below the adaptive floor (_minLimit) so a
    // deliberate ops tune can shed load; the adaptive controller (when enabled) may
    // later re-adjust within its own bounds.
    private void SetTunedLimitLocked(int limit)
    {
        if (_tunedLimitExpiresAt == 0)
        {
            _untunedTargetLimit = _targetLimit;
        }

        _tunedLimitExpiresAt = _timeProvider.GetTimestamp() + _tunedLimitDurationTicks;
        var next = Clamp(limit, TunableFloor, _maxLimit);
        if (next == _targetLimit)
        {
            return;
        }

        _lastAdjustmentDirection = next > _targetLimit ? 1 : -1;
        _targetLimit = next;
        _adjustmentCount++;
    }

    // Restores the target the gate had before the first tune, so an adaptive gate resumes where it was.
    private void RestoreExpiredTuneLocked()
    {
        if (_tunedLimitExpiresAt == 0 || _timeProvider.GetTimestamp() < _tunedLimitExpiresAt)
        {
            return;
        }

        _tunedLimitExpiresAt = 0;
        SetTargetLimitLocked(_untunedTargetLimit);
        DrainWaitersLocked();
    }

    private void SetTargetLimitLocked(int targetLimit)
    {
        var nextLimit = Clamp(targetLimit, _minLimit, _maxLimit);
        if (nextLimit == _targetLimit)
        {
            return;
        }

        _lastAdjustmentDirection = nextLimit > _targetLimit ? 1 : -1;
        _targetLimit = nextLimit;
        _adjustmentCount++;
    }

    private void DrainWaitersLocked()
    {
        while (_inFlight < _targetLimit && NextWaiterLocked() is { } node)
        {
            var waiter = node.Value;
            node.List!.Remove(node);
            var elapsedTicks = Math.Max(0, _timeProvider.GetTimestamp() - waiter.EnqueuedAtTimestamp);
            RecordQueueWaitLocked(elapsedTicks * 1000d / _timestampFrequency);
            _inFlight++;
            waiter.Completion.SetResult(true);
        }
    }

    // Requests that make many lookups must not hold back callers that need a single slot.
    private LinkedListNode<QueuedWaiter>? NextWaiterLocked()
    {
        if (_returners.First is { } returner &&
            (_arrivals.First is null || _returnersSinceArrival < MaxReturnersPerArrival))
        {
            _returnersSinceArrival = _arrivals.First is null ? 0 : _returnersSinceArrival + 1;
            return returner;
        }

        _returnersSinceArrival = 0;
        return _arrivals.First;
    }

    private void RecordQueueWaitLocked(double waitMs)
    {
        // Seed from the first sample only: an average that has decayed to zero is still an average,
        // so one queued wait must not jump it straight to that wait's raw value.
        _queueWaitEwmaMs = _hasQueueWaitSample
            ? (_queueWaitEwmaMs * 0.8) + (waitMs * 0.2)
            : waitMs;
        _hasQueueWaitSample = true;
    }

    private static int Clamp(int value, int min, int max)
        => Math.Min(max, Math.Max(min, value));

    private static string FormatAdjustmentDirection(int direction)
        => direction switch
        {
            > 0 => "increase",
            < 0 => "decrease",
            _ => "none"
        };

    private static long MillisecondsToTimestampTicks(int milliseconds, long timestampFrequency)
    {
        if (milliseconds <= 0)
        {
            return 0;
        }

        return (long)(timestampFrequency * (milliseconds / 1000d));
    }
}

internal enum GateQueuePosition
{
    Back,
    AheadOfArrivals,
}

internal readonly record struct QueuedWaiter(
    TaskCompletionSource<bool> Completion,
    long EnqueuedAtTimestamp);

internal readonly record struct QueryConcurrencyGateSnapshot(
    bool AdaptiveEnabled,
    int CurrentLimit,
    int MinLimit,
    int MaxLimit,
    int InFlight,
    int AvailableSlots,
    int QueuedWaiters,
    double TargetDurationMs,
    double DurationEwmaMs,
    double QueueWaitEwmaMs,
    long AdjustmentCount,
    string LastAdjustmentDirection);
