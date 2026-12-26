// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Middleware;

internal sealed class AuditEventCollector : IAuditLog
{
    internal ConcurrentQueue<AuditEvent> Events { get; } = new();

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        Events.Enqueue(auditEvent);
        return Task.FromResult<string?>("audit-test");
    }
}
