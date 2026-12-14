// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Core.Features.Alerts.Abstractions;

// Every dispatcher task reads and updates the same per-channel row, so the notification cap
// and the delivery circuit are fleet-wide rather than multiplied by the task count.
public interface IAlertChannelDeliveryStateStore
{
    // Counts one send in the channel's fixed one-minute window; false when the window is full.
    Task<bool> TryCountSendAsync(AlertChannelSendWindow window, CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetCircuitOpenUntilAsync(AlertChannelType channel, CancellationToken cancellationToken = default);

    // Admits a delivery while the circuit is closed; once it has been open long enough,
    // exactly one caller across the fleet claims the half-open probe.
    Task<AlertCircuitAdmission> TryAdmitDeliveryAsync(AlertCircuitProbe probe, CancellationToken cancellationToken = default);

    // Only a successful probe closes an open circuit.
    Task CloseCircuitAsync(AlertChannelType channel, CancellationToken cancellationToken = default);

    // A success admitted while the circuit was closed ends the streak without reopening a circuit another task tripped.
    Task ResetDeadLetterStreakAsync(AlertChannelType channel, CancellationToken cancellationToken = default);
}

public enum AlertCircuitAdmission
{
    Denied,
    Closed,
    Probe,
}

public sealed record AlertChannelSendWindow(AlertChannelType Channel, int MaxSends, DateTimeOffset Now);

public sealed record AlertCircuitProbe(AlertChannelType Channel, DateTimeOffset Now, DateTimeOffset ProbeUntil);

public sealed record AlertCircuitTrip(AlertChannelType Channel, int Threshold, DateTimeOffset OpenUntil);

// A claimed dispatch whose delivery is exhausted. CircuitTrip is the circuit its dead-letter counts toward;
// none while circuit breaking is off.
public sealed record AlertDeadLetter
{
    public required long DispatchId { get; init; }

    public required Guid ClaimToken { get; init; }

    public required AlertChannelType Channel { get; init; }

    public required DateTimeOffset AttemptedAt { get; init; }

    public string? ErrorMessage { get; init; }

    public AlertCircuitTrip? CircuitTrip { get; init; }
}

public enum AlertDeadLetterOutcome
{
    // Another worker holds the dispatch now; nothing was written.
    ClaimLost,
    DeadLettered,
    // This dead-letter completed the channel's streak and opened its circuit.
    CircuitOpened,
}
