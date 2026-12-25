// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.AuditLog;

internal static partial class AuditLogPostgresLog
{
    public static void BatchDropped(ILogger logger, IReadOnlyList<AuditEvent> auditEvents, Exception cause)
    {
        StoreUnreachable(logger, auditEvents.Count, cause);
        foreach (var auditEvent in auditEvents)
        {
            EventDropped(logger, auditEvent);
        }
    }

    // With the row lost, this line is the only record of who did what.
    public static void EventDropped(ILogger logger, AuditEvent auditEvent, Exception? cause = null)
        => EventNotPersisted(
            logger,
            auditEvent.Action,
            auditEvent.Outcome,
            LogValueRedactor.SanitizeForLog(auditEvent.Actor),
            auditEvent.ActorType,
            auditEvent.ResourceType,
            LogValueRedactor.SanitizeForLog(auditEvent.ResourceId),
            auditEvent.Timestamp,
            auditEvent.CorrelationId,
            cause);

    [LoggerMessage(
        EventId = 7301,
        Level = LogLevel.Error,
        Message = "Failed to persist audit event '{Action}' ({Outcome}) by {Actor} ({ActorType}) on {ResourceType} '{ResourceId}' at {OccurredAt} [CorrelationId: {CorrelationId}]. The event has been dropped.")]
    private static partial void EventNotPersisted(
        ILogger logger,
        string action,
        AuditOutcome outcome,
        string actor,
        AuditActorType actorType,
        string resourceType,
        string resourceId,
        DateTimeOffset occurredAt,
        string correlationId,
        Exception? exception);

    [LoggerMessage(
        EventId = 7304,
        Level = LogLevel.Warning,
        Message = "Failed to persist a batch of {Count} audit events together; retrying each event on its own.")]
    public static partial void BatchRecordFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        EventId = 7305,
        Level = LogLevel.Error,
        Message = "Failed to reach the audit store for a batch of {Count} audit events. The batch has been dropped.")]
    private static partial void StoreUnreachable(ILogger logger, int count, Exception exception);
}
