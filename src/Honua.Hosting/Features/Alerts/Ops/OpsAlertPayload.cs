// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Alerts.Ops;

internal sealed record OpsAlertPayload
{
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("severity")]
    public required string Severity { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("body")]
    public required string Body { get; init; }

    [JsonPropertyName("installName")]
    public string? InstallName { get; init; }

    [JsonPropertyName("openSince")]
    public DateTimeOffset? OpenSince { get; init; }

    [JsonPropertyName("whatToDo")]
    public string? WhatToDo { get; init; }

    [JsonPropertyName("consoleUrl")]
    public string? ConsoleUrl { get; init; }

    [JsonPropertyName("consolePage")]
    public string? ConsolePage { get; init; }

    [JsonPropertyName("reminderGuidance")]
    public string? ReminderGuidance { get; init; }

    [JsonPropertyName("attributes")]
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("operationInstanceId")]
    public string? OperationInstanceId { get; init; }

    [JsonPropertyName("correlationId")]
    public string? CorrelationId { get; init; }

    [JsonPropertyName("auditId")]
    public string? AuditId { get; init; }

    [JsonPropertyName("findingId")]
    public string? FindingId { get; init; }

    [JsonPropertyName("proposalId")]
    public string? ProposalId { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.General, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OpsAlertPayload))]
internal sealed partial class OpsNotificationJsonContext : JsonSerializerContext
{
}
