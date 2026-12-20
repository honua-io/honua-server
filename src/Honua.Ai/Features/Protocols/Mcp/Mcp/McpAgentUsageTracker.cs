// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp;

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

// Tracks per-layer and per-tool agent usage in a bounded in-memory window while exporting
// only strictly low-cardinality OpenTelemetry counters (no tenant, layer, or intent tags).
internal sealed class McpAgentUsageTracker
{
    internal const string DefaultProtocolFamily = "mcp";

    internal const string UnscopedLayerKey = "unscoped";

    private static readonly string[] LayerArgKeys =
        ["layer", "layerId", "layerName", "serviceName", "collection", "collectionId"];

    private static readonly Counter<long> UsageRequests = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.mcp.agent.usage.requests",
        unit: "{request}",
        description: "Count of MCP agent tool requests by tool, protocol family, outcome, and refusal class.");

    private static readonly Counter<long> UsageBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.mcp.agent.usage.bytes",
        unit: "By",
        description: "Bytes returned by MCP agent tool invocations by tool and protocol family.");

    private readonly object _gate = new();
    private readonly Dictionary<BucketKey, BucketState> _buckets = [];
    private readonly McpAgentUsageOptions _options;
    private readonly TimeProvider _timeProvider;
    private long _droppedBuckets;

    public McpAgentUsageTracker(
        IOptions<McpAgentUsageOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        _options = options?.Value ?? new McpAgentUsageOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal static McpAgentRefusalClass ClassifyRefusal(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            return McpAgentRefusalClass.None;
        }

        var normalized = errorCode.ToLowerInvariant();
        if (ContainsAny(normalized, "unauth", "forbidden", "access_denied", "permission", "auth"))
        {
            return McpAgentRefusalClass.Auth;
        }

        if (ContainsAny(normalized, "capability", "undeclared", "unsupported", "not_permitted", "not_allowed"))
        {
            return McpAgentRefusalClass.Capability;
        }

        if (ContainsAny(normalized, "invalid", "validation", "bad_request", "missing_"))
        {
            return McpAgentRefusalClass.Validation;
        }

        return McpAgentRefusalClass.Other;
    }

    internal static string RefusalValue(McpAgentRefusalClass refusal) => refusal switch
    {
        McpAgentRefusalClass.None => "none",
        McpAgentRefusalClass.Auth => "auth",
        McpAgentRefusalClass.Capability => "capability",
        McpAgentRefusalClass.Validation => "validation",
        McpAgentRefusalClass.Other => "other",
        _ => "other",
    };

    internal static string ExtractLayerKey(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } obj)
        {
            return UnscopedLayerKey;
        }

        foreach (var key in LayerArgKeys)
        {
            if (obj.TryGetProperty(key, out var value)
                && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var raw = value.ToString().Trim();
                if (!string.IsNullOrEmpty(raw) && raw.Length <= 128)
                {
                    return raw;
                }
            }
        }

        return UnscopedLayerKey;
    }

    internal static string? ExtractIntentHint(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        return obj.TryGetProperty("intent", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    internal static long EstimateReturnedBytes(McpToolsCallResult result)
    {
        long total = 0;
        foreach (var block in result.Content)
        {
            total += block.Text is null ? 0 : Encoding.UTF8.GetByteCount(block.Text);
            total += block.Data is null ? 0 : Encoding.UTF8.GetByteCount(block.Data);
        }

        if (result.StructuredContent is { } structured)
        {
            total += Encoding.UTF8.GetByteCount(structured.GetRawText());
        }

        return total;
    }

    internal void Record(McpAgentUsageEvent usageEvent)
    {
        ArgumentNullException.ThrowIfNull(usageEvent);
        var refusal = ClassifyRefusal(usageEvent.ErrorCode);
        var outcome = refusal == McpAgentRefusalClass.None ? "ok" : "refused";
        var tool = NormalizeToken(usageEvent.ToolName, McpTelemetry.UnknownToolName);
        var family = NormalizeToken(usageEvent.ProtocolFamily, DefaultProtocolFamily);
        var bytes = Math.Max(0, usageEvent.BytesReturned);
        RecordMetrics(new MetricSample(tool, family, outcome, refusal, bytes));

        var observedAt = usageEvent.ObservedAt ?? _timeProvider.GetUtcNow();
        var layer = NormalizeToken(usageEvent.LayerKey, UnscopedLayerKey);
        var intent = _options.CaptureAgentIntent ? SanitizeIntent(usageEvent.Intent) : null;
        var key = new BucketKey(layer, tool, family);
        lock (_gate)
        {
            UpdateBucket(key, new BucketUpdate(observedAt, bytes, refusal, intent));
        }
    }

    internal McpAgentUsageSnapshot Snapshot(TimeSpan? window = null, int limit = 10)
    {
        var effectiveWindow = window is { TotalSeconds: > 0 } w
            ? w
            : TimeSpan.FromMinutes(Math.Max(1, _options.DefaultWindowMinutes));
        var effectiveLimit = Math.Clamp(limit, 1, 100);
        var cutoff = _timeProvider.GetUtcNow() - effectiveWindow;

        List<McpAgentLayerUsageSummary> summaries;
        long dropped;
        lock (_gate)
        {
            dropped = _droppedBuckets;
            summaries = BuildSummaries(cutoff);
        }

        return new McpAgentUsageSnapshot
        {
            Window = effectiveWindow,
            IntentCaptureEnabled = _options.CaptureAgentIntent,
            DroppedBuckets = dropped,
            TopByRequests = summaries
                .OrderByDescending(item => item.Requests)
                .ThenBy(item => item.LayerKey, StringComparer.Ordinal)
                .Take(effectiveLimit)
                .ToArray(),
            TopByRefusals = summaries
                .Where(item => item.Refusals > 0)
                .OrderByDescending(item => item.Refusals)
                .ThenBy(item => item.LayerKey, StringComparer.Ordinal)
                .Take(effectiveLimit)
                .ToArray(),
        };
    }

    private static void RecordMetrics(MetricSample sample)
    {
        UsageRequests.Add(
            1,
            new KeyValuePair<string, object?>("tool", sample.Tool),
            new KeyValuePair<string, object?>("protocol_family", sample.Family),
            new KeyValuePair<string, object?>("outcome", sample.Outcome),
            new KeyValuePair<string, object?>("refusal_class", RefusalValue(sample.Refusal)));
        if (sample.Bytes > 0)
        {
            UsageBytes.Add(
                sample.Bytes,
                new KeyValuePair<string, object?>("tool", sample.Tool),
                new KeyValuePair<string, object?>("protocol_family", sample.Family));
        }
    }

    private void UpdateBucket(BucketKey key, BucketUpdate update)
    {
        if (!_buckets.TryGetValue(key, out var state))
        {
            if (_buckets.Count >= Math.Max(1, _options.MaxTrackedBuckets))
            {
                _droppedBuckets++;
                return;
            }

            state = new BucketState();
            _buckets[key] = state;
        }

        state.Add(update, Math.Max(0, _options.MaxIntentSamplesPerBucket));
    }

    private List<McpAgentLayerUsageSummary> BuildSummaries(DateTimeOffset cutoff)
    {
        var result = new List<McpAgentLayerUsageSummary>();
        foreach (var (key, state) in _buckets)
        {
            var summary = state.Summarize(key, cutoff);
            if (summary is not null)
            {
                result.Add(summary);
            }
        }

        return result;
    }

    private string? SanitizeIntent(string? intent)
    {
        if (string.IsNullOrWhiteSpace(intent))
        {
            return null;
        }

        var maxLen = Math.Max(1, _options.MaxIntentLength);
        var builder = new StringBuilder(Math.Min(intent.Length, maxLen));
        foreach (var ch in intent.Trim())
        {
            if (builder.Length >= maxLen)
            {
                break;
            }

            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }

        var sanitized = builder.ToString().Trim();
        return sanitized.Length == 0 ? null : sanitized;
    }

    private static bool ContainsAny(string text, params string[] terms)
        => terms.Any(term => text.Contains(term, StringComparison.Ordinal));

    private static string NormalizeToken(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private readonly record struct BucketKey(string LayerKey, string ToolName, string ProtocolFamily);

    private readonly record struct MetricSample(
        string Tool,
        string Family,
        string Outcome,
        McpAgentRefusalClass Refusal,
        long Bytes);

    private readonly record struct BucketUpdate(
        DateTimeOffset ObservedAt,
        long Bytes,
        McpAgentRefusalClass Refusal,
        string? Intent);

    private sealed class BucketState
    {
        private readonly List<(DateTimeOffset At, long Bytes, McpAgentRefusalClass Refusal, string? Intent)> _entries = [];

        public void Add(BucketUpdate update, int maxIntents)
        {
            var intent = maxIntents > 0 ? update.Intent : null;
            _entries.Add((update.ObservedAt, update.Bytes, update.Refusal, intent));
            if (_entries.Count > 512)
            {
                _entries.RemoveRange(0, _entries.Count - 512);
            }
        }

        public McpAgentLayerUsageSummary? Summarize(BucketKey key, DateTimeOffset cutoff)
        {
            _entries.RemoveAll(entry => entry.At < cutoff);
            if (_entries.Count == 0)
            {
                return null;
            }

            var intents = _entries
                .Select(entry => entry.Intent)
                .Where(intent => intent is not null)
                .Select(intent => intent!)
                .Take(5)
                .ToArray();
            return new McpAgentLayerUsageSummary
            {
                LayerKey = key.LayerKey,
                ToolName = key.ToolName,
                ProtocolFamily = key.ProtocolFamily,
                Requests = _entries.Count,
                Refusals = _entries.Count(entry => entry.Refusal != McpAgentRefusalClass.None),
                AuthRefusals = _entries.Count(entry => entry.Refusal == McpAgentRefusalClass.Auth),
                CapabilityRefusals = _entries.Count(entry => entry.Refusal == McpAgentRefusalClass.Capability),
                BytesReturned = _entries.Sum(entry => entry.Bytes),
                IntentSamples = intents,
            };
        }
    }
}
