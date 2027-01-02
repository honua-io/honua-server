// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Features.Admin.Models;

internal sealed class ObservabilityAlertEventResponse
{
    public required long EventId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? RuleId { get; init; }

    public string? RuleName { get; init; }

    public long? ZoneId { get; init; }

    public required string Source { get; init; }

    public string? Title { get; init; }

    public string? Body { get; init; }

    public string? WhatToDo { get; init; }

    public string? JobId { get; init; }

    public string? OperationInstanceId { get; init; }

    public string? CorrelationId { get; init; }

    public string? ProposalId { get; init; }

    public string? FindingId { get; init; }

    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    public IReadOnlyList<ObservabilityAlertDeliveryResponse>? Deliveries { get; init; }

    public required string ServiceId { get; init; }

    public int? LayerId { get; init; }

    public long? ObjectId { get; init; }

    public string? TriggerType { get; init; }

    public required string Severity { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required string IncidentStatus { get; init; }

    public required long IncidentDurationMs { get; init; }

    public required string LifecycleStatus { get; init; }

    public DateTimeOffset? AcknowledgedAt { get; init; }

    public string? AcknowledgedBy { get; init; }

    public DateTimeOffset? SuppressedUntil { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    public string? ResolvedBy { get; init; }

    public required string ResourceRef { get; init; }
}

internal sealed class ObservabilityAlertDeliveryResponse
{
    public required string Channel { get; init; }

    public required string Status { get; init; }

    public DateTimeOffset? DeliveredAt { get; init; }
}

internal sealed class ObservabilityAlertEventPageResponse
{
    public EvidencePosture? EvidencePosture { get; init; }

    public required IReadOnlyList<ObservabilityAlertEventResponse> Items { get; init; }

    public string? NextCursor { get; init; }
}

internal sealed class ObservabilityAlertAcknowledgeRequest
{
    public string? Note { get; init; }
}

internal sealed class ObservabilityAlertSuppressRequest
{
    public required DateTimeOffset SuppressUntil { get; init; }

    public string? Note { get; init; }
}

internal sealed class ObservabilityAlertResolveRequest
{
    public string? Note { get; init; }
}
