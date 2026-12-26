// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit.Helpers;

/// <summary>
/// Thread-safe deterministic <see cref="TimeProvider"/> for unit and component tests.
/// Supports manual clock advancement, absolute timestamp updates, monotonic timestamps,
/// and both one-shot and periodic timers.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset? startUtcNow = null)
    {
        _utcNow = startUtcNow?.ToUniversalTime() ?? DateTimeOffset.UnixEpoch;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public void SetUtcNow(DateTimeOffset utcNow)
    {
        List<(TimerCallback Callback, object? State)>? dueCallbacks;
        lock (_gate)
        {
            _utcNow = utcNow.ToUniversalTime();
            dueCallbacks = CollectDueCallbacksLocked();
        }

        InvokeCallbacks(dueCallbacks);
    }

    public void Advance(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "ManualTimeProvider cannot advance backwards.");
        }

        List<(TimerCallback Callback, object? State)>? dueCallbacks;
        lock (_gate)
        {
            _utcNow = _utcNow.Add(duration);
            dueCallbacks = CollectDueCallbacksLocked();
        }

        InvokeCallbacks(dueCallbacks);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var timer = new ManualTimer(this, callback, state);
        List<(TimerCallback Callback, object? State)>? dueCallbacks = null;
        lock (_gate)
        {
            _timers.Add(timer);
            if (UpdateTimerScheduleLocked(timer, dueTime, period))
            {
                dueCallbacks = [(callback, state)];
            }
        }

        InvokeCallbacks(dueCallbacks);
        return timer;
    }

    private List<(TimerCallback Callback, object? State)>? CollectDueCallbacksLocked()
    {
        List<(TimerCallback Callback, object? State)>? dueCallbacks = null;

        foreach (var timer in _timers.ToArray())
        {
            if (timer.IsDisposed || timer.DueAt is null || timer.DueAt.Value > _utcNow)
            {
                continue;
            }

            dueCallbacks ??= [];
            dueCallbacks.Add((timer.Callback, timer.State));

            if (timer.Period == Timeout.InfiniteTimeSpan || timer.Period <= TimeSpan.Zero)
            {
                timer.DueAt = null;
            }
            else
            {
                timer.DueAt = _utcNow.Add(timer.Period);
            }
        }

        return dueCallbacks;
    }

    private bool UpdateTimerScheduleLocked(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        if (timer.IsDisposed)
        {
            return false;
        }

        timer.Period = period;
        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            timer.DueAt = null;
            return false;
        }

        if (dueTime < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dueTime), dueTime, "Timer dueTime cannot be negative unless infinite.");
        }

        if (dueTime == TimeSpan.Zero)
        {
            timer.DueAt = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
                ? null
                : _utcNow.Add(period);
            return true;
        }

        timer.DueAt = _utcNow.Add(dueTime);
        return false;
    }

    private void RemoveTimer(ManualTimer timer)
    {
        lock (_gate)
        {
            timer.IsDisposed = true;
            timer.DueAt = null;
            _timers.Remove(timer);
        }
    }

    private static void InvokeCallbacks(List<(TimerCallback Callback, object? State)>? dueCallbacks)
    {
        if (dueCallbacks is null)
        {
            return;
        }

        foreach (var (callback, state) in dueCallbacks)
        {
            callback(state);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;

        public object? State { get; } = state;

        public DateTimeOffset? DueAt { get; set; }

        public TimeSpan Period { get; set; } = Timeout.InfiniteTimeSpan;

        public bool IsDisposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var fireImmediately = false;
            lock (owner._gate)
            {
                if (IsDisposed)
                {
                    return false;
                }

                fireImmediately = owner.UpdateTimerScheduleLocked(this, dueTime, period);
            }

            if (fireImmediately)
            {
                Callback(State);
            }

            return true;
        }

        public void Dispose() => owner.RemoveTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
