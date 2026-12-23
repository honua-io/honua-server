// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

internal sealed class AlertDeliveryOutcomeTracker : IAlertDeliveryHealthTracker
{
    internal const int DefaultWindowSize = 20;
    internal const int DefaultUnhealthyConsecutiveFailures = 3;

    private readonly int _windowSize;
    private readonly int _unhealthyThreshold;
    private readonly ConcurrentDictionary<AlertChannelType, ChannelWindow> _channels = new();

    public AlertDeliveryOutcomeTracker(
        int windowSize = DefaultWindowSize,
        int unhealthyThreshold = DefaultUnhealthyConsecutiveFailures)
    {
        if (windowSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        if (unhealthyThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(unhealthyThreshold), "Unhealthy threshold must be positive.");
        }

        _windowSize = windowSize;
        _unhealthyThreshold = unhealthyThreshold;
    }

    public void RecordSuccess(AlertChannelType channel, DateTimeOffset timestamp)
    {
        var window = _channels.GetOrAdd(channel, _ => new ChannelWindow(_windowSize, _unhealthyThreshold));
        window.RecordSuccess(timestamp.ToUniversalTime());
    }

    public void RecordFailure(AlertChannelType channel, DateTimeOffset timestamp, string? errorSummary)
    {
        var window = _channels.GetOrAdd(channel, _ => new ChannelWindow(_windowSize, _unhealthyThreshold));
        window.RecordFailure(timestamp.ToUniversalTime(), AlertDeliveryErrorSummaries.ToSanitizedSummary(errorSummary));
    }

    public AlertDeliveryHealthSnapshot GetSnapshot()
    {
        var channels = _channels
            .OrderBy(static pair => pair.Key)
            .Select(static pair => pair.Value.Snapshot(pair.Key))
            .ToArray();

        return new AlertDeliveryHealthSnapshot
        {
            Channels = channels,
            DegradedChannelCount = channels.Count(static c => c.Status == AlertDeliverySinkHealthStatus.Degraded),
            UnhealthyChannelCount = channels.Count(static c => c.Status == AlertDeliverySinkHealthStatus.Unhealthy),
            RecentFailureCount = channels.Sum(static c => (long)c.RecentFailureCount),
        };
    }

    private sealed class ChannelWindow(int capacity, int unhealthyThreshold)
    {
        private readonly Lock _gate = new();
        private readonly bool[] _outcomes = new bool[capacity];
        private int _nextIndex;
        private int _count;
        private int _successCount;
        private int _failureCount;
        private int _consecutiveFailures;
        private DateTimeOffset? _lastSuccessAt;
        private DateTimeOffset? _lastFailureAt;
        private string? _lastFailureSummary;

        public void RecordSuccess(DateTimeOffset timestamp)
        {
            lock (_gate)
            {
                EvictIfFull();
                _outcomes[_nextIndex] = true;
                _nextIndex = (_nextIndex + 1) % _outcomes.Length;
                _count++;
                _successCount++;
                _consecutiveFailures = 0;
                _lastSuccessAt = timestamp;
            }
        }

        public void RecordFailure(DateTimeOffset timestamp, string? summary)
        {
            lock (_gate)
            {
                EvictIfFull();
                _outcomes[_nextIndex] = false;
                _nextIndex = (_nextIndex + 1) % _outcomes.Length;
                _count++;
                _failureCount++;
                _consecutiveFailures++;
                _lastFailureAt = timestamp;
                _lastFailureSummary = summary ?? AlertDeliveryErrorSummaries.Failed;
            }
        }

        public AlertDeliveryChannelHealthSnapshot Snapshot(AlertChannelType channel)
        {
            lock (_gate)
            {
                return new AlertDeliveryChannelHealthSnapshot
                {
                    ChannelType = channel,
                    Status = Classify(),
                    RecentSuccessCount = _successCount,
                    RecentFailureCount = _failureCount,
                    ConsecutiveFailureCount = _consecutiveFailures,
                    LastSuccessAt = _lastSuccessAt,
                    LastFailureAt = _lastFailureAt,
                    LastFailureSummary = _lastFailureSummary,
                };
            }
        }

        private void EvictIfFull()
        {
            if (_count < _outcomes.Length)
            {
                return;
            }

            if (_outcomes[_nextIndex])
            {
                _successCount--;
            }
            else
            {
                _failureCount--;
            }

            _count--;
            if (_consecutiveFailures > _failureCount)
            {
                _consecutiveFailures = _failureCount;
            }
        }

        private AlertDeliverySinkHealthStatus Classify()
        {
            if (_count == 0)
            {
                return AlertDeliverySinkHealthStatus.Unknown;
            }

            if (_consecutiveFailures >= unhealthyThreshold)
            {
                return AlertDeliverySinkHealthStatus.Unhealthy;
            }

            return _failureCount > 0
                ? AlertDeliverySinkHealthStatus.Degraded
                : AlertDeliverySinkHealthStatus.Healthy;
        }
    }
}
