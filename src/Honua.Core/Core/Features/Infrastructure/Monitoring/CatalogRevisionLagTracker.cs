// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Monitoring;

public readonly record struct CatalogRevisionLagSnapshot
{
    public required string TaskId { get; init; }

    public required long CurrentRevision { get; init; }

    public required TimeSpan MaxObservedLag { get; init; }

    public required TimeSpan PendingLag { get; init; }

    public required int SampleCount { get; init; }

    public TimeSpan EffectiveLag => PendingLag > MaxObservedLag ? PendingLag : MaxObservedLag;
}

public readonly record struct CatalogRevisionObservation
{
    public required long Revision { get; init; }

    public required DateTimeOffset GeneratedAt { get; init; }

    public DateTimeOffset LoadedAt { get; init; }
}

// Thread-safe, bounded in-process tracker for per-task catalog revision and invalidation convergence lag.
public sealed class CatalogRevisionLagTracker
{
    private const int MaxSamples = 64;

    private readonly Lock _gate = new();
    private readonly Queue<LagSample> _samples = new(MaxSamples);
    private readonly TimeProvider _clock;
    private readonly string _taskId;

    private long _currentRevision = -1;
    private long _pendingBaselineRevision = -1;
    private DateTimeOffset? _pendingInvalidationSince;

    public CatalogRevisionLagTracker(TimeProvider? timeProvider = null, string? taskId = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
        _taskId = string.IsNullOrWhiteSpace(taskId)
            ? (string.IsNullOrWhiteSpace(Environment.MachineName) ? "unknown" : Environment.MachineName)
            : taskId.Trim();
    }

    public void RecordInvalidationInitiated(DateTimeOffset? initiatedAt = null)
    {
        var timestamp = initiatedAt ?? _clock.GetUtcNow();
        lock (_gate)
        {
            if (_pendingInvalidationSince is null || timestamp < _pendingInvalidationSince.Value)
            {
                _pendingInvalidationSince = timestamp;
                _pendingBaselineRevision = _currentRevision;
            }
        }
    }

    public void RecordRevisionServed(long revision, DateTimeOffset generatedAt)
        => RecordRevisionServed(new CatalogRevisionObservation
        {
            Revision = revision,
            GeneratedAt = generatedAt,
            LoadedAt = DateTimeOffset.UnixEpoch,
        });

    public void RecordRevisionServed(CatalogRevisionObservation observation)
    {
        if (observation.Revision < 0)
        {
            return;
        }

        HonuaCacheMetrics.RecordCatalogRevision(observation.Revision);
        var now = _clock.GetUtcNow();
        TimeSpan? observedLag;

        lock (_gate)
        {
            observedLag = RecordRevisionLocked(observation, now);
        }

        if (observedLag is { } recorded)
        {
            HonuaCacheMetrics.RecordInvalidationLag(recorded);
        }
    }

    private TimeSpan? RecordRevisionLocked(CatalogRevisionObservation observation, DateTimeOffset now)
    {
        var previous = _currentRevision;
        if (observation.Revision > previous)
        {
            var lag = ComputeConvergenceLag(now, previous, observation.GeneratedAt);
            _currentRevision = observation.Revision;
            _pendingInvalidationSince = null;
            _pendingBaselineRevision = -1;
            if (lag is { } measured)
            {
                EnqueueSampleLocked(now, measured);
            }

            return lag;
        }

        if (_pendingInvalidationSince is { } pendingSince
            && HasReloadedSincePending(observation, pendingSince))
        {
            var lag = ClampNonNegative(now - pendingSince);
            _pendingInvalidationSince = null;
            _pendingBaselineRevision = -1;
            EnqueueSampleLocked(now, lag);
            return lag;
        }

        return null;
    }

    private static bool HasReloadedSincePending(CatalogRevisionObservation observation, DateTimeOffset pendingSince)
        => (observation.LoadedAt > DateTimeOffset.UnixEpoch && observation.LoadedAt >= pendingSince)
           || (observation.GeneratedAt > DateTimeOffset.UnixEpoch && observation.GeneratedAt >= pendingSince);

    public CatalogRevisionLagSnapshot GetSnapshot(DateTimeOffset now, TimeSpan window)
    {
        var cutoff = now - (window > TimeSpan.Zero ? window : TimeSpan.FromMinutes(15));
        lock (_gate)
        {
            var maxLag = TimeSpan.Zero;
            var count = 0;
            foreach (var sample in _samples)
            {
                if (sample.ObservedAt < cutoff)
                {
                    continue;
                }

                count++;
                if (sample.Lag > maxLag)
                {
                    maxLag = sample.Lag;
                }
            }

            var pendingLag = _pendingInvalidationSince is { } since && _currentRevision <= _pendingBaselineRevision
                ? ClampNonNegative(now - since)
                : TimeSpan.Zero;

            return new CatalogRevisionLagSnapshot
            {
                TaskId = _taskId,
                CurrentRevision = Math.Max(0, _currentRevision),
                MaxObservedLag = maxLag,
                PendingLag = pendingLag,
                SampleCount = count,
            };
        }
    }

    private TimeSpan? ComputeConvergenceLag(DateTimeOffset now, long previousRevision, DateTimeOffset generatedAt)
    {
        if (_pendingInvalidationSince is { } pendingSince)
        {
            return ClampNonNegative(now - pendingSince);
        }

        if (previousRevision >= 0 && generatedAt > DateTimeOffset.UnixEpoch)
        {
            return ClampNonNegative(now - generatedAt);
        }

        return null;
    }

    private void EnqueueSampleLocked(DateTimeOffset observedAt, TimeSpan lag)
    {
        if (_samples.Count >= MaxSamples)
        {
            _samples.Dequeue();
        }

        _samples.Enqueue(new LagSample(observedAt, lag));
    }

    private static TimeSpan ClampNonNegative(TimeSpan duration)
        => duration > TimeSpan.Zero ? duration : TimeSpan.Zero;

    private readonly record struct LagSample(DateTimeOffset ObservedAt, TimeSpan Lag);
}
