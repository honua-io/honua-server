// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts.Ops;

internal sealed record OpsNotification
{
    public required string Source { get; init; }

    public required AlertSeverity Severity { get; init; }

    public required string Title { get; init; }

    public required string Body { get; init; }

    public required string DedupeIdentifier { get; init; }

    public DateTimeOffset? OpenSince { get; init; }

    public string? WhatToDo { get; init; }

    public OpsConsolePage? ConsolePage { get; init; }

    public string? ReminderGuidance { get; init; }

    public string? JobId { get; init; }
    public string? OperationInstanceId { get; init; }
    public string? CorrelationId { get; init; }
    public string? AuditId { get; init; }
    public string? ProposalId { get; init; }
    public string? FindingId { get; init; }

    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}

// A Console page an operator is sent to: its path under the Console's public base URL and the name people know it by.
internal sealed record OpsConsolePage(string Path, string Name)
{
    public static OpsConsolePage Finding(string findingId)
        => new($"operate/copilot#finding-{Uri.EscapeDataString(findingId)}", "the Findings page under Operate");

    public static OpsConsolePage Approval(string proposalId)
        => new($"inbox?proposalId={Uri.EscapeDataString(proposalId)}", "the approval Inbox");
}
