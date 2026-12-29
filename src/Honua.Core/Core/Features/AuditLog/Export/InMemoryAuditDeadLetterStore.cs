// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog.Export;

public sealed record DeadLetteredAuditBatch
{
    public required IReadOnlyList<AuditEvent> Events { get; init; }

    public required string SinkType { get; init; }

    public required string Error { get; init; }

    public required DateTimeOffset FailedAt { get; init; }
}

// A failed forward must not drop events; recent batches are kept within bounded limits so an operator can replay them.
public sealed class InMemoryAuditDeadLetterStore
{
    public const int DefaultMaxBatches = 1_000;

    public const int DefaultMaxEvents = 50_000;

    private readonly object _gate = new();
    private readonly Queue<DeadLetteredAuditBatch> _batches = new();
    private readonly int _maxBatches;
    private readonly int _maxEvents;
    private long _eventCount;
    private long _droppedBatchCount;
    private long _droppedEventCount;

    public InMemoryAuditDeadLetterStore()
        : this(DefaultMaxBatches, DefaultMaxEvents)
    {
    }

    public InMemoryAuditDeadLetterStore(int maxBatches, int maxEvents)
    {
        _maxBatches = maxBatches > 0 ? maxBatches : DefaultMaxBatches;
        _maxEvents = maxEvents > 0 ? maxEvents : DefaultMaxEvents;
    }

    public long DroppedBatchCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedBatchCount;
            }
        }
    }

    public long DroppedEventCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedEventCount;
            }
        }
    }

    public Task StoreAsync(IReadOnlyList<AuditEvent> events, string sinkType, string error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(sinkType);

        var batch = new DeadLetteredAuditBatch
        {
            Events = events.ToArray(),
            SinkType = sinkType,
            Error = error ?? string.Empty,
            FailedAt = DateTimeOffset.UtcNow,
        };

        lock (_gate)
        {
            _batches.Enqueue(batch);
            _eventCount += batch.Events.Count;
            while (_batches.Count > _maxBatches || _eventCount > _maxEvents)
            {
                var dropped = _batches.Dequeue();
                _eventCount -= dropped.Events.Count;
                _droppedBatchCount++;
                _droppedEventCount += dropped.Events.Count;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeadLetteredAuditBatch>> ListAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<DeadLetteredAuditBatch> snapshot = _batches.ToArray();
            return Task.FromResult(snapshot);
        }
    }
}
