// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Ai.Protocols.Mcp;

namespace Honua.Server.Features.Operations.Status;

public sealed class OperateAgentUsageView
{
    private const string UsageSource = "MCP tool calls on this replica (Mcp:AgentUsage)";
    private const string ReplicaLocalScope = "replica-local";

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("available")]
    public required bool Available { get; init; }

    [JsonPropertyName("scope")]
    public string Scope { get; init; } = ReplicaLocalScope;

    [JsonPropertyName("windowMinutes")]
    public int WindowMinutes { get; init; }

    [JsonPropertyName("intentCaptureEnabled")]
    public bool IntentCaptureEnabled { get; init; }

    [JsonPropertyName("droppedBuckets")]
    public long DroppedBuckets { get; init; }

    [JsonPropertyName("topByRequests")]
    public IReadOnlyList<OperateAgentLayerUsageView> TopByRequests { get; init; } = [];

    [JsonPropertyName("topByRefusals")]
    public IReadOnlyList<OperateAgentLayerUsageView> TopByRefusals { get; init; } = [];

    internal static OperateAgentUsageView From(McpAgentUsageTracker? tracker)
    {
        if (tracker is null)
        {
            return new OperateAgentUsageView { Source = UsageSource, Available = false };
        }

        var snapshot = tracker.Snapshot();
        return new OperateAgentUsageView
        {
            Source = UsageSource,
            Available = true,
            WindowMinutes = (int)snapshot.Window.TotalMinutes,
            IntentCaptureEnabled = snapshot.IntentCaptureEnabled,
            DroppedBuckets = snapshot.DroppedBuckets,
            TopByRequests = snapshot.TopByRequests.Select(OperateAgentLayerUsageView.From).ToList(),
            TopByRefusals = snapshot.TopByRefusals.Select(OperateAgentLayerUsageView.From).ToList(),
        };
    }
}

public sealed class OperateAgentLayerUsageView
{
    [JsonPropertyName("layer")]
    public required string Layer { get; init; }

    [JsonPropertyName("tool")]
    public required string Tool { get; init; }

    [JsonPropertyName("protocolFamily")]
    public required string ProtocolFamily { get; init; }

    [JsonPropertyName("requests")]
    public required long Requests { get; init; }

    [JsonPropertyName("refusals")]
    public required long Refusals { get; init; }

    [JsonPropertyName("authRefusals")]
    public required long AuthRefusals { get; init; }

    [JsonPropertyName("capabilityRefusals")]
    public required long CapabilityRefusals { get; init; }

    [JsonPropertyName("bytesReturned")]
    public required long BytesReturned { get; init; }

    [JsonPropertyName("intentSamples")]
    public required IReadOnlyList<string> IntentSamples { get; init; }

    internal static OperateAgentLayerUsageView From(McpAgentLayerUsageSummary summary) => new()
    {
        Layer = summary.LayerKey,
        Tool = summary.ToolName,
        ProtocolFamily = summary.ProtocolFamily,
        Requests = summary.Requests,
        Refusals = summary.Refusals,
        AuthRefusals = summary.AuthRefusals,
        CapabilityRefusals = summary.CapabilityRefusals,
        BytesReturned = summary.BytesReturned,
        IntentSamples = summary.IntentSamples,
    };
}
