// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Observability.Abstractions;

public sealed record OpsHeartbeatHealthMetrics
{
    // Null when a task that is not ready reports while another task is ready.
    public bool? ReadinessHealthy { get; init; }

    // True when a task stays not ready for several minutes while another task is ready;
    // does not change ReadinessHealthy or trigger the stack readiness alarm.
    public bool? TaskNotReady { get; init; }

    public bool? MigrationFailed { get; init; }

    public bool? AlertDeliveryDegraded { get; init; }

    public long? AlertDeliveryFailedCount { get; init; }

    public long? FailedJobsCount { get; init; }

    public long? QueueBacklogDepth { get; init; }

    public int? SelfCheckFailures { get; init; }
}

public interface IOpsHeartbeatPublisher
{
    Task PublishAsync(string stackName, CancellationToken cancellationToken);

    Task PublishAsync(string stackName, OpsHeartbeatHealthMetrics metrics, CancellationToken cancellationToken)
        => PublishAsync(stackName, cancellationToken);
}
