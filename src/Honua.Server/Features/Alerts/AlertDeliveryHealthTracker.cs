// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

internal sealed class AlertDeliveryHealthTracker : IAlertDeliveryHealthTracker
{
    internal const int DefaultPersistentFailureThreshold = 3;
    private const int MaxFailureClassLength = 32;

    private readonly int _persistentFailureThreshold;
    private readonly Lock _gate = new();
    private readonly Dictionary<AlertChannelType, SinkState> _states = [];

    public AlertDeliveryHealthTracker(int persistentFailureThreshold = DefaultPersistentFailureThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(persistentFailureThreshold, 1);

        _persistentFailureThreshold = persistentFailureThreshold;
    }

    public void RecordSuccess(AlertChannelType channel, DateTimeOffset timestamp)
    {
        lock (_gate)
        {
            var state = GetOrCreateState(channel);
            state.RecentSuccessCount = SaturatingIncrement(state.RecentSuccessCount);
            state.ConsecutiveFailureCount = 0;
            state.LastFailureClass = null;
            state.Status = AlertSinkHealthStatus.Healthy;
        }
    }

    public void RecordFailure(AlertChannelType channel, DateTimeOffset timestamp, string failureClass)
    {
        var sanitized = SanitizeFailureClass(failureClass);
        lock (_gate)
        {
            var state = GetOrCreateState(channel);
            state.RecentFailureCount = SaturatingIncrement(state.RecentFailureCount);
            state.ConsecutiveFailureCount = state.ConsecutiveFailureCount == int.MaxValue
                ? int.MaxValue
                : state.ConsecutiveFailureCount + 1;
            state.LastFailureAt = timestamp;
            state.LastFailureClass = sanitized;
            if (state.Status != AlertSinkHealthStatus.Misconfigured)
            {
                state.Status = state.ConsecutiveFailureCount >= _persistentFailureThreshold
                    ? AlertSinkHealthStatus.Unhealthy
                    : AlertSinkHealthStatus.Degraded;
            }
        }
    }

    public void RecordMisconfigured(AlertChannelType channel, DateTimeOffset timestamp)
    {
        lock (_gate)
        {
            var state = GetOrCreateState(channel);
            state.LastFailureAt = timestamp;
            state.LastFailureClass = "misconfigured";
            state.Status = AlertSinkHealthStatus.Misconfigured;
        }
    }

    public AlertDeliveryHealthSummary GetSummary()
    {
        lock (_gate)
        {
            if (_states.Count == 0)
            {
                return AlertDeliveryHealthSummary.Healthy;
            }

            var snapshots = _states
                .OrderBy(static pair => pair.Key)
                .Select(static pair => pair.Value.ToSnapshot(pair.Key))
                .ToArray();
            var isDegraded = snapshots.Any(static s => s.Status != AlertSinkHealthStatus.Healthy);
            var totalFailures = snapshots.Sum(static s => s.RecentFailureCount);

            return new AlertDeliveryHealthSummary
            {
                IsDegraded = isDegraded,
                TotalFailureCount = totalFailures,
                Sinks = snapshots,
            };
        }
    }

    internal IReadOnlyList<AlertChannelType> RecordConfigurationSelfCheck(
        AlertDeliveryOptions options,
        DateTimeOffset timestamp)
    {
        var misconfigured = EvaluateSinkConfiguration(options);
        foreach (var channel in misconfigured)
        {
            RecordMisconfigured(channel, timestamp);
        }

        return misconfigured;
    }

    internal static IReadOnlyList<AlertChannelType> EvaluateSinkConfiguration(AlertDeliveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var invalid = new List<AlertChannelType>();
        var dispatch = options.Dispatch;

        if (dispatch.AwsSns is { } sns && !IsValidSnsTopicArn(sns.TopicArn))
        {
            invalid.Add(AlertChannelType.AwsSns);
        }

        if (dispatch.AwsSqs is { } sqs && !IsValidHttpsUri(sqs.QueueUrl))
        {
            invalid.Add(AlertChannelType.AwsSqs);
        }

        if (dispatch.Slack is { } slack && !IsValidHttpsUri(slack.WebhookUrl))
        {
            invalid.Add(AlertChannelType.Slack);
        }

        if (dispatch.Teams is { } teams && !IsValidHttpsUri(teams.WebhookUrl))
        {
            invalid.Add(AlertChannelType.MicrosoftTeams);
        }

        return invalid;
    }

    private static bool IsValidSnsTopicArn(string? topicArn)
    {
        if (string.IsNullOrWhiteSpace(topicArn))
        {
            return false;
        }

        var parts = topicArn.Split(':');
        return parts.Length == 6
            && string.Equals(parts[0], "arn", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(parts[1])
            && string.Equals(parts[2], "sns", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(parts[3])
            && !string.IsNullOrWhiteSpace(parts[4])
            && !string.IsNullOrWhiteSpace(parts[5]);
    }

    private static bool IsValidHttpsUri(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(uri.Host);

    private static string SanitizeFailureClass(string? failureClass)
    {
        if (string.IsNullOrWhiteSpace(failureClass))
        {
            return "delivery-failed";
        }

        var chars = new char[Math.Min(failureClass.Length, MaxFailureClassLength)];
        var count = 0;
        foreach (var ch in failureClass)
        {
            if (count == chars.Length)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                chars[count++] = char.ToLowerInvariant(ch);
            }
        }

        return count == 0 ? "delivery-failed" : new string(chars, 0, count);
    }

    private static long SaturatingIncrement(long value)
        => value == long.MaxValue ? long.MaxValue : value + 1;

    private SinkState GetOrCreateState(AlertChannelType channel)
    {
        if (!_states.TryGetValue(channel, out var state))
        {
            state = new SinkState();
            _states[channel] = state;
        }

        return state;
    }

    private sealed class SinkState
    {
        public AlertSinkHealthStatus Status { get; set; } = AlertSinkHealthStatus.Healthy;

        public long RecentSuccessCount { get; set; }

        public long RecentFailureCount { get; set; }

        public int ConsecutiveFailureCount { get; set; }

        public DateTimeOffset? LastFailureAt { get; set; }

        public string? LastFailureClass { get; set; }

        public AlertSinkHealthSnapshot ToSnapshot(AlertChannelType channel) => new()
        {
            Channel = channel,
            Status = Status,
            RecentSuccessCount = RecentSuccessCount,
            RecentFailureCount = RecentFailureCount,
            ConsecutiveFailureCount = ConsecutiveFailureCount,
            LastFailureAt = LastFailureAt,
            LastFailureClass = LastFailureClass,
        };
    }
}
