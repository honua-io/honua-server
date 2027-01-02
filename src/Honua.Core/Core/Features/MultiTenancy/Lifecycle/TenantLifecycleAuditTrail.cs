// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Features.MultiTenancy.Lifecycle;

public sealed partial class TenantLifecycleAuditTrail(
    IAuditLog auditLog,
    TimeProvider? timeProvider = null,
    ILogger<TenantLifecycleAuditTrail>? logger = null)
{
    private static readonly TimeSpan PostCommitAuditTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<TenantLifecycleAuditTrail>.Instance;

    public async Task RecordAsync(
        TenantLifecycleActor actor,
        TenantRecord tenant,
        string action)
    {
        var auditEvent = new AuditEvent
        {
            Timestamp = _timeProvider.GetUtcNow(),
            EventType = AuditEventType.ConfigChange,
            Actor = string.IsNullOrEmpty(actor.Actor) ? AuditEvent.AnonymousActor : actor.Actor,
            ActorType = actor.ActorType,
            ResourceType = "tenant",
            ResourceId = tenant.TenantId,
            Action = action,
            Outcome = AuditOutcome.Success,
            CorrelationId = actor.CorrelationId,
            RemoteIp = actor.RemoteIp,
            UserAgent = actor.UserAgent,
            Details = $"{{\"status\":\"{tenant.Status}\"}}",
        };

        using var auditTimeout = new CancellationTokenSource(PostCommitAuditTimeout, _timeProvider);
        try
        {
            await auditLog.RecordAsync(auditEvent, auditTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The catalog change is committed, so a lost audit write must not report the change as failed.
            AuditEventDropped(_logger, tenant.TenantId, action, exception);
        }
    }

    [LoggerMessage(
        EventId = 116403,
        Level = LogLevel.Error,
        Message = "Tenant '{TenantId}' was changed by '{Action}', but its audit event could not be written.")]
    private static partial void AuditEventDropped(ILogger logger, string tenantId, string action, Exception exception);
}
