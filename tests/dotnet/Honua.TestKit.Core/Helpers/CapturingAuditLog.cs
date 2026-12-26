// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Thread-safe <see cref="IAuditLog"/> test double that captures recorded <see cref="AuditEvent"/> entries in order.
/// </summary>
public sealed class CapturingAuditLog : IAuditLog
{
    private readonly ConcurrentQueue<AuditEvent> _events = new();
    private readonly ConcurrentQueue<CancellationToken> _tokens = new();

    public bool IsPersisted { get; init; } = true;

    public string? AssignedEventId { get; init; } = "audit-test";

    public Func<AuditEvent, CancellationToken, Task<string?>>? OnRecordAsync { get; set; }

    public IReadOnlyList<AuditEvent> Events => _events.ToArray();

    public IReadOnlyList<CancellationToken> CapturedTokens => _tokens.ToArray();

    public void Clear()
    {
        _events.Clear();
        _tokens.Clear();
    }

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        _tokens.Enqueue(cancellationToken);
        _events.Enqueue(auditEvent);

        if (OnRecordAsync is not null)
        {
            return OnRecordAsync(auditEvent, cancellationToken);
        }

        return Task.FromResult(AssignedEventId);
    }
}
