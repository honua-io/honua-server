// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp;

public sealed class McpAgentUsageOptions
{
    public const string SectionName = "Mcp:AgentUsage";

    public bool CaptureAgentIntent { get; set; }

    public int MaxTrackedBuckets { get; set; } = 512;

    public int MaxIntentLength { get; set; } = 240;

    public int MaxIntentSamplesPerBucket { get; set; } = 5;

    public int DefaultWindowMinutes { get; set; } = 60;

    public int MaxRetentionMinutes { get; set; } = 1440;
}

internal enum McpAgentRefusalClass
{
    None,
    Auth,
    Capability,
    Validation,
    Other,
}

internal sealed record McpAgentUsageEvent
{
    public required string ToolName { get; init; }

    public required string LayerKey { get; init; }

    public string ProtocolFamily { get; init; } = McpAgentUsageTracker.DefaultProtocolFamily;

    public long BytesReturned { get; init; }

    public string? ErrorCode { get; init; }

    public string? Intent { get; init; }

    public DateTimeOffset? ObservedAt { get; init; }
}

internal sealed record McpAgentLayerUsageSummary
{
    public required string LayerKey { get; init; }

    public required string ToolName { get; init; }

    public required string ProtocolFamily { get; init; }

    public required long Requests { get; init; }

    public required long Refusals { get; init; }

    public required long AuthRefusals { get; init; }

    public required long CapabilityRefusals { get; init; }

    public required long BytesReturned { get; init; }

    public required IReadOnlyList<string> IntentSamples { get; init; }
}

internal sealed record McpAgentUsageSnapshot
{
    public required TimeSpan Window { get; init; }

    public required bool IntentCaptureEnabled { get; init; }

    public required long DroppedBuckets { get; init; }

    public required IReadOnlyList<McpAgentLayerUsageSummary> TopByRequests { get; init; }

    public required IReadOnlyList<McpAgentLayerUsageSummary> TopByRefusals { get; init; }
}
