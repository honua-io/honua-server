// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Core.Features.Alerts.Abstractions;

public enum AlertSinkHealthStatus
{
    Healthy = 0,

    Degraded = 1,

    Unhealthy = 2,

    Misconfigured = 3,
}

public sealed record AlertSinkHealthSnapshot
{
    public required AlertChannelType Channel { get; init; }

    public required AlertSinkHealthStatus Status { get; init; }

    public long RecentSuccessCount { get; init; }

    public long RecentFailureCount { get; init; }

    public int ConsecutiveFailureCount { get; init; }

    public DateTimeOffset? LastFailureAt { get; init; }

    public string? LastFailureClass { get; init; }
}

public sealed record AlertDeliveryHealthSummary
{
    public static AlertDeliveryHealthSummary Healthy { get; } = new()
    {
        IsDegraded = false,
        TotalFailureCount = 0,
        Sinks = [],
    };

    public required bool IsDegraded { get; init; }

    public required long TotalFailureCount { get; init; }

    public required IReadOnlyList<AlertSinkHealthSnapshot> Sinks { get; init; }
}

public interface IAlertDeliveryHealthTracker
{
    void RecordSuccess(AlertChannelType channel, DateTimeOffset timestamp);

    void RecordFailure(AlertChannelType channel, DateTimeOffset timestamp, string failureClass);

    void RecordMisconfigured(AlertChannelType channel, DateTimeOffset timestamp);

    AlertDeliveryHealthSummary GetSummary();
}
