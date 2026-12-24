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
    internal static readonly TimeSpan RecentOutcomeAge = TimeSpan.FromHours(1);

    // One failed attempt that a later one made good is an ordinary retry, not a degraded channel.
    private const int DegradedRecoveredFailures = 2;

    private readonly TimeProvider _clock;
    private readonly int _windowSize;
    private readonly int _unhealthyThreshold;
    private readonly ConcurrentDictionary<AlertChannelType, ChannelWindow> _channels = new();

    public AlertDeliveryOutcomeTracker(
        TimeProvider clock,
        int windowSize = DefaultWindowSize,
        int unhealthyThreshold = DefaultUnhealthyConsecutiveFailures)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (windowSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        if (unhealthyThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(unhealthyThreshold), "Unhealthy threshold must be positive.");
        }

        _clock = clock;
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
        var recentSince = _clock.GetUtcNow() - RecentOutcomeAge;
        var channels = _channels
            .OrderBy(static pair => pair.Key)
            .Select(pair => pair.Value.Snapshot(pair.Key, recentSince))
            .ToArray();

        return new AlertDeliveryHealthSnapshot
        {
            Channels = channels,
            DegradedChannelCount = channels.Count(static c => c.Status == AlertDeliverySinkHealthStatus.Degraded),
            UnhealthyChannelCount = channels.Count(static c => c.Status == AlertDeliverySinkHealthStatus.Unhealthy),
            RecentFailureCount = channels.Sum(static c => (long)c.RecentFailureCount),
        };
    }

    private enum DeliveryResult
    {
        Succeeded,
        Failed,
    }

    private readonly record struct Outcome(DateTimeOffset At, DeliveryResult Result);

    private sealed class ChannelWindow(int capacity, int unhealthyThreshold)
    {
        private readonly Lock _gate = new();
        private readonly Queue<Outcome> _outcomes = new(capacity);
        private DateTimeOffset? _lastSuccessAt;
        private DateTimeOffset? _lastFailureAt;
        private string? _lastFailureSummary;

        public void RecordSuccess(DateTimeOffset timestamp)
        {
            lock (_gate)
            {
                Record(new(timestamp, DeliveryResult.Succeeded));
                _lastSuccessAt = timestamp;
            }
        }

        public void RecordFailure(DateTimeOffset timestamp, string? summary)
        {
            lock (_gate)
            {
                Record(new(timestamp, DeliveryResult.Failed));
                _lastFailureAt = timestamp;
                _lastFailureSummary = summary ?? AlertDeliveryErrorSummaries.Failed;
            }
        }

        public AlertDeliveryChannelHealthSnapshot Snapshot(AlertChannelType channel, DateTimeOffset recentSince)
        {
            lock (_gate)
            {
                var recent = _outcomes.Where(outcome => outcome.At > recentSince).ToArray();
                var recentFailures = recent.Count(static outcome => outcome.Result == DeliveryResult.Failed);
                var consecutiveFailures = _outcomes.Reverse().TakeWhile(static outcome => outcome.Result == DeliveryResult.Failed).Count();
                return new AlertDeliveryChannelHealthSnapshot
                {
                    ChannelType = channel,
                    Status = Classify(recentFailures, consecutiveFailures),
                    RecentSuccessCount = recent.Length - recentFailures,
                    RecentFailureCount = recentFailures,
                    ConsecutiveFailureCount = consecutiveFailures,
                    LastSuccessAt = _lastSuccessAt,
                    LastFailureAt = _lastFailureAt,
                    LastFailureSummary = _lastFailureSummary,
                };
            }
        }

        private void Record(Outcome outcome)
        {
            if (_outcomes.Count == capacity)
            {
                _outcomes.Dequeue();
            }

            _outcomes.Enqueue(outcome);
        }

        // A persistent failure stays until a delivery succeeds; anything milder needs recent evidence.
        private AlertDeliverySinkHealthStatus Classify(int recentFailures, int consecutiveFailures)
        {
            if (consecutiveFailures >= unhealthyThreshold)
            {
                return AlertDeliverySinkHealthStatus.Unhealthy;
            }

            var lastAttemptFailed = consecutiveFailures > 0;
            if (recentFailures >= DegradedRecoveredFailures || (lastAttemptFailed && recentFailures > 0))
            {
                return AlertDeliverySinkHealthStatus.Degraded;
            }

            return lastAttemptFailed
                ? AlertDeliverySinkHealthStatus.Unknown
                : AlertDeliverySinkHealthStatus.Healthy;
        }
    }
}
