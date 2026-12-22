// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Observability.Abstractions;

public sealed record OpsHeartbeatSnapshot
{
    public bool IsReady { get; init; } = true;

    public long? FailedJobsCount { get; init; }

    public long? QueueBacklogDepth { get; init; }

    public bool MigrationFailed { get; init; }

    public int? SelfCheckFailures { get; init; }

    public bool AlertDeliveryDegraded { get; init; }

    public long AlertDeliveryFailedCount { get; init; }

    public DateTimeOffset? Timestamp { get; init; }

    public static OpsHeartbeatSnapshot HealthyDefault { get; } = new();
}

public interface IOpsHeartbeatPublisher
{
    Task PublishAsync(string stackName, CancellationToken cancellationToken);

    Task PublishAsync(string stackName, OpsHeartbeatSnapshot snapshot, CancellationToken cancellationToken)
        => PublishAsync(stackName, cancellationToken);
}
