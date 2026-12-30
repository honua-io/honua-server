// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Server.Features.Admin.Models;

internal static class ObservabilityAlertEventResponseMapper
{
    public static ObservabilityAlertEventResponse Map(AlertEventSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var notice = Notice(summary);

        return new ObservabilityAlertEventResponse
        {
            EventId = summary.EventId,
            RuleId = summary.RuleId,
            RuleName = summary.RuleName,
            ZoneId = summary.ZoneId,
            Source = summary.Source.ToString().ToLowerInvariant(),
            Title = notice?.Title,
            Body = notice?.Body,
            WhatToDo = notice?.WhatToDo,
            JobId = notice?.JobId,
            OperationInstanceId = notice?.OperationInstanceId,
            CorrelationId = notice?.CorrelationId,
            ProposalId = notice?.ProposalId,
            Attributes = notice?.Attributes,
            Deliveries = Deliveries(summary),
            ServiceId = summary.ServiceId,
            LayerId = summary.LayerId,
            ObjectId = summary.ObjectId,
            TriggerType = summary.TriggerType?.ToString().ToLowerInvariant(),
            Severity = summary.Severity.ToString().ToLowerInvariant(),
            OccurredAt = summary.OccurredAt,
            IncidentStatus = summary.IncidentStatus.ToString().ToLowerInvariant(),
            IncidentDurationMs = summary.IncidentDurationMs,
            LifecycleStatus = summary.LifecycleStatus.ToString().ToLowerInvariant(),
            AcknowledgedAt = summary.AcknowledgedAt,
            AcknowledgedBy = summary.AcknowledgedBy,
            SuppressedUntil = summary.SuppressedUntil,
            ResolvedAt = summary.ResolvedAt,
            ResolvedBy = summary.ResolvedBy,
            ResourceRef = "alert/" + summary.EventId.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static OpsAlertPayload? Notice(AlertEventSummary summary)
        => summary.NoticeJson is { } json
            ? JsonSerializer.Deserialize(json, OpsNotificationJsonContext.Default.OpsAlertPayload)
            : null;

    // Absent, not empty: no channel was set up, or the delivery record is past its retention.
    public static ObservabilityAlertDeliveryResponse[]? Deliveries(AlertEventSummary summary)
        => summary.Deliveries.Count == 0
            ? null
            : [.. summary.Deliveries.Select(delivery => new ObservabilityAlertDeliveryResponse
            {
                Channel = delivery.Channel.ToExternalName(),
                Status = JsonNamingPolicy.CamelCase.ConvertName(delivery.Status.ToString()),
                DeliveredAt = delivery.DeliveredAt,
            })];
}
