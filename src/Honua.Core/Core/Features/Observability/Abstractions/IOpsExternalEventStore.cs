// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Core.Features.Observability.Abstractions;

public interface IOpsExternalEventStore
{
    Task<OpsExternalEvent> AppendAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken = default);

    // Newest first. A page shorter than the requested size is the last one.
    Task<IReadOnlyList<OpsExternalEvent>> ReadRecentAsync(OpsExternalEventQuery query, CancellationToken cancellationToken = default);

    // Every stored event, whatever its kind, newest first.
    Task<OpsStoredEventPage> ListStoredAsync(OpsStoredEventQuery query, CancellationToken cancellationToken = default);

    // The latest event of each lasting condition whose events are all older than the given time.
    Task<IReadOnlyList<OpsExternalEvent>> ReadUnchangedConditionsAsync(DateTimeOffset unchangedSince, CancellationToken cancellationToken = default);
}

public interface IOpsEventQueueClient
{
    Task<IReadOnlyList<OpsEventQueueMessage>> ReceiveAsync(CancellationToken cancellationToken);

    Task DeleteAsync(string receiptHandle, CancellationToken cancellationToken);
}

// Called after durable ingestion and before acknowledgement, including duplicate deliveries.
// Implementations must be idempotent by event id and fence the target release themselves.
public interface IOpsExternalEventConsumer
{
    Task HandleAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken);
}
