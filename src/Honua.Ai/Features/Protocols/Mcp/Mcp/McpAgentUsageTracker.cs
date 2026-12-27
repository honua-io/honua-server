// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp;

// Tracks per-layer and per-tool agent usage in bounded minute-aggregated sliding windows
// while exporting only strictly low-cardinality OpenTelemetry counters.
internal sealed partial class McpAgentUsageTracker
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
        unit: "bytes",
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
        if (IsAuthRefusal(normalized))
        {
            return McpAgentRefusalClass.Auth;
        }

        if (ContainsAny(normalized, "capability", "undeclared", "unsupported", "not_permitted", "not_allowed"))
        {
            return McpAgentRefusalClass.Capability;
        }

        if (ContainsAny(normalized, McpErrorMapper.Codes.InvalidArgument, "invalid", "validation", "bad_request", "missing_"))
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
        _ => "other",
    };

    internal static string ExtractLayerKey(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } obj)
        {
            return UnscopedLayerKey;
        }

        var composite = TryReadServiceLayerKey(obj);
        if (composite is not null)
        {
            return composite;
        }

        foreach (var key in LayerArgKeys)
        {
            var value = TryReadBoundedToken(obj, key);
            if (value is not null)
            {
                return value;
            }
        }

        return UnscopedLayerKey;
    }

    internal static string? ExtractIntentHint(JsonElement? arguments)
        => arguments is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("intent", out var value)
                ? McpModernProtocol.TryGetString(value)
                : null;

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
        var tool = NormalizeToken(usageEvent.ToolName, McpTelemetry.UnknownToolName);
        var family = NormalizeToken(usageEvent.ProtocolFamily, DefaultProtocolFamily);
        var bytes = Math.Max(0, usageEvent.BytesReturned);
        RecordMetrics(new MetricSample
        {
            Tool = tool,
            Family = family,
            Outcome = refusal == McpAgentRefusalClass.None ? "ok" : "refused",
            Refusal = refusal,
            Bytes = bytes,
        });

        var observedAt = usageEvent.ObservedAt ?? _timeProvider.GetUtcNow();
        var retentionCutoffMinute = ToMinute(GetRetentionCutoff(observedAt));
        var update = new BucketUpdate
        {
            Minute = ToMinute(observedAt),
            Bytes = bytes,
            Refusal = refusal,
            Intent = _options.CaptureAgentIntent ? SanitizeIntent(usageEvent.Intent) : null,
        };
        var key = new BucketKey(NormalizeToken(usageEvent.LayerKey, UnscopedLayerKey), tool, family);
        lock (_gate)
        {
            UpdateBucket(key, update, retentionCutoffMinute);
        }
    }

    internal McpAgentUsageSnapshot Snapshot(TimeSpan? window = null, int limit = 10)
    {
        var effectiveWindow = window is { TotalSeconds: > 0 } w
            ? w
            : TimeSpan.FromMinutes(Math.Max(1, _options.DefaultWindowMinutes));
        var effectiveLimit = Math.Clamp(limit, 1, 100);
        var cutoffMinute = ToMinute(_timeProvider.GetUtcNow() - effectiveWindow);
        var maxIntents = Math.Max(0, _options.MaxIntentSamplesPerBucket);

        List<McpAgentLayerUsageSummary> summaries;
        long dropped;
        lock (_gate)
        {
            dropped = _droppedBuckets;
            summaries = BuildSummaries(cutoffMinute, maxIntents);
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

    private DateTimeOffset GetRetentionCutoff(DateTimeOffset referenceTime)
    {
        var minutes = Math.Max(Math.Max(1, _options.DefaultWindowMinutes), _options.MaxRetentionMinutes);
        return referenceTime - TimeSpan.FromMinutes(minutes);
    }

    private static long ToMinute(DateTimeOffset timestamp) => timestamp.ToUnixTimeSeconds() / 60;

    private static bool IsAuthRefusal(string normalized)
        => string.Equals(normalized, McpErrorMapper.Codes.InsufficientScope, StringComparison.Ordinal)
            || string.Equals(normalized, McpErrorMapper.Codes.PermissionDenied, StringComparison.Ordinal)
            || string.Equals(normalized, McpErrorMapper.Codes.Unauthenticated, StringComparison.Ordinal)
            || ContainsAny(normalized, "unauth", "forbidden", "access_denied", "permission", "insufficient_scope", "auth");

    private static string? TryReadServiceLayerKey(JsonElement obj)
    {
        var serviceId = TryReadBoundedToken(obj, "serviceId");
        if (serviceId is null)
        {
            return null;
        }

        var layerIndex = TryReadBoundedToken(obj, "serviceLayerIndex");
        return layerIndex is null ? serviceId : $"{serviceId}:{layerIndex}";
    }

    private static string? TryReadBoundedToken(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value))
        {
            return null;
        }

        var raw = value.ValueKind switch
        {
            JsonValueKind.String => McpModernProtocol.TryGetString(value)?.Trim(),
            JsonValueKind.Number => value.ToString().Trim(),
            _ => null,
        };
        return !string.IsNullOrEmpty(raw) && raw.Length <= 128 ? raw : null;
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

    private void UpdateBucket(BucketKey key, BucketUpdate update, long retentionCutoffMinute)
    {
        if (!_buckets.TryGetValue(key, out var state))
        {
            if (_buckets.Count >= Math.Max(1, _options.MaxTrackedBuckets))
            {
                ReclaimExpiredBuckets(retentionCutoffMinute);
                if (_buckets.Count >= Math.Max(1, _options.MaxTrackedBuckets))
                {
                    _droppedBuckets++;
                    return;
                }
            }

            state = new BucketState();
            _buckets[key] = state;
        }

        state.Add(update, retentionCutoffMinute, Math.Max(0, _options.MaxIntentSamplesPerBucket));
    }

    private void ReclaimExpiredBuckets(long retentionCutoffMinute)
    {
        var expired = _buckets
            .Where(pair => pair.Value.Prune(retentionCutoffMinute))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in expired)
        {
            _buckets.Remove(key);
        }
    }

    private List<McpAgentLayerUsageSummary> BuildSummaries(long cutoffMinute, int maxIntents)
    {
        var result = new List<McpAgentLayerUsageSummary>();
        foreach (var (key, state) in _buckets)
        {
            var summary = state.Summarize(key, cutoffMinute, maxIntents);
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

    private sealed record MetricSample
    {
        public required string Tool { get; init; }
        public required string Family { get; init; }
        public required string Outcome { get; init; }
        public required McpAgentRefusalClass Refusal { get; init; }
        public required long Bytes { get; init; }
    }

    private sealed record BucketUpdate
    {
        public required long Minute { get; init; }
        public required long Bytes { get; init; }
        public required McpAgentRefusalClass Refusal { get; init; }
        public string? Intent { get; init; }
    }
}
