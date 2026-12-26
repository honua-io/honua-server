// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

// Oversized geometry becomes a reference, and a payload that still does not fit is replaced with an explicit rejection and is still enqueued.
internal static class AlertPayloadBounds
{
    private const string AttributesProperty = "attributes";

    private const string GeometryProperty = "geometryWkbHex";

    internal const int SnsLimitBytes = 256 * 1024;

    internal const int SqsLimitBytes = 256 * 1024;

    internal const int DefaultLimitBytes = 1024 * 1024;

    internal static AlertEventEnvelope Fit(AlertEventEnvelope alertEvent, ImmutableArray<AlertChannelType> channels)
    {
        ArgumentNullException.ThrowIfNull(alertEvent);
        if (channels.IsDefaultOrEmpty)
        {
            return alertEvent;
        }

        var limit = LimitBytes(channels);
        var payload = alertEvent.PayloadJson ?? "{}";
        if (Encoding.UTF8.GetByteCount(payload) <= limit)
        {
            return alertEvent;
        }

        var node = ParsePayload(payload);
        var geometryHex = node[GeometryProperty] is JsonValue geometryValue && geometryValue.TryGetValue<string>(out var hex)
            ? hex
            : null;
        node.Remove(GeometryProperty);
        node["geometryOmitted"] = true;
        node["geometryByteLength"] = geometryHex is null ? 0 : geometryHex.Length / 2;
        node["geometryRef"] = string.Create(
            CultureInfo.InvariantCulture,
            $"feature:{alertEvent.LayerId}/{alertEvent.ObjectId}@{alertEvent.Generation}");

        payload = node.ToJsonString();
        if (Encoding.UTF8.GetByteCount(payload) <= limit)
        {
            return alertEvent with { PayloadJson = payload };
        }

        var attributeJson = node[AttributesProperty]?.ToJsonString();
        node.Remove(AttributesProperty);
        node["attributesOmitted"] = true;
        node["attributeByteLength"] = attributeJson is null ? 0 : Encoding.UTF8.GetByteCount(attributeJson);
        payload = node.ToJsonString();
        if (Encoding.UTF8.GetByteCount(payload) <= limit)
        {
            return alertEvent with { PayloadJson = payload };
        }

        var rejected = new JsonObject
        {
            ["payloadRejected"] = true,
            ["reason"] = "payload exceeds the selected channel limit",
            ["limitBytes"] = limit,
            ["serviceId"] = alertEvent.ServiceId,
            ["layerId"] = alertEvent.LayerId,
            ["objectId"] = alertEvent.ObjectId,
            ["ruleId"] = alertEvent.RuleId,
            ["generation"] = alertEvent.Generation,
            ["trigger"] = alertEvent.TriggerType.ToString()
        };
        return alertEvent with { PayloadJson = rejected.ToJsonString() };
    }

    // The alert as status: which rule fired for which feature, without the feature's own fields and shape.
    internal static AlertEventEnvelope WithoutFeatureSnapshot(AlertEventEnvelope alertEvent)
    {
        ArgumentNullException.ThrowIfNull(alertEvent);
        var node = ParsePayload(alertEvent.PayloadJson ?? "{}");
        node.Remove(AttributesProperty);
        node.Remove(GeometryProperty);
        return alertEvent with { PayloadJson = node.ToJsonString() };
    }

    private static JsonObject ParsePayload(string payload)
    {
        try
        {
            return JsonNode.Parse(payload) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    internal static int LimitBytes(ImmutableArray<AlertChannelType> channels)
    {
        return channels.IsDefaultOrEmpty
            ? int.MaxValue
            : channels.Select(LimitBytes).Min();
    }

    internal static int LimitBytes(AlertChannelType channel)
        => channel switch
        {
            AlertChannelType.AwsSns => SnsLimitBytes,
            AlertChannelType.AwsSqs => SqsLimitBytes,
            AlertChannelType.Slack => SqsLimitBytes,
            AlertChannelType.MicrosoftTeams => SqsLimitBytes,
            _ => DefaultLimitBytes
        };
}
