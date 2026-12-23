// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Core.Features.Alerts.Abstractions;

public enum AlertDeliverySinkHealthStatus
{
    Unknown = 0,

    Healthy = 1,

    Degraded = 2,

    Unhealthy = 3,
}

public sealed record AlertDeliveryChannelHealthSnapshot
{
    public required AlertChannelType ChannelType { get; init; }

    public required AlertDeliverySinkHealthStatus Status { get; init; }

    public required int RecentSuccessCount { get; init; }

    public required int RecentFailureCount { get; init; }

    public required int ConsecutiveFailureCount { get; init; }

    public DateTimeOffset? LastSuccessAt { get; init; }

    public DateTimeOffset? LastFailureAt { get; init; }

    public string? LastFailureSummary { get; init; }
}

public sealed record AlertDeliveryHealthSnapshot
{
    public required IReadOnlyList<AlertDeliveryChannelHealthSnapshot> Channels { get; init; }

    public required int DegradedChannelCount { get; init; }

    public required int UnhealthyChannelCount { get; init; }

    public required long RecentFailureCount { get; init; }
}

public interface IAlertDeliveryHealthTracker
{
    void RecordSuccess(AlertChannelType channel, DateTimeOffset timestamp);

    void RecordFailure(AlertChannelType channel, DateTimeOffset timestamp, string? errorSummary);

    AlertDeliveryHealthSnapshot GetSnapshot();
}
