// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Infrastructure.Middleware;

// What the current request has already written to the audit log. A handler that records its own resource event
// (service.delete, alert_rule.create) makes the generic admin.{method} row for the same request redundant.
// Authentication and authorization decisions do not describe the change itself, so they are not counted.
internal sealed class RequestAuditRecords
{
    public bool HasResourceEvent { get; private set; }

    public void Observe(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (auditEvent.EventType is not (AuditEventType.Authentication or AuditEventType.Authorization))
        {
            HasResourceEvent = true;
        }
    }
}

internal sealed class RequestTrackingAuditLog(IAuditLog inner, RequestAuditRecords records) : IAuditLog
{
    public bool IsPersisted => inner.IsPersisted;

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        records.Observe(auditEvent);
        return inner.RecordAsync(auditEvent, cancellationToken);
    }

    public Task RecordBatchAsync(IReadOnlyList<AuditEvent> auditEvents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvents);
        foreach (var auditEvent in auditEvents)
        {
            records.Observe(auditEvent);
        }

        return inner.RecordBatchAsync(auditEvents, cancellationToken);
    }
}
