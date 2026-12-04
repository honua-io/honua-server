// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

// Writes an alert as a one-element CloudEvents 1.0 JSON batch. The Azure SDK's CloudEvent type
// serializes through reflection, which the Native AOT host cannot run.
internal static class AlertCloudEventEncoder
{
    public static ReadOnlyMemory<byte> Encode(AlertEventEnvelope alertEvent)
    {
        ArgumentNullException.ThrowIfNull(alertEvent);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("specversion", "1.0");
            writer.WriteString("id", alertEvent.DedupeKey);
            writer.WriteString("source", $"/honua/alerts/rules/{alertEvent.RuleId}");
            writer.WriteString("type", $"Honua.Alert.{alertEvent.TriggerType}");
            writer.WriteString("time", alertEvent.OccurredAt);
            writer.WriteString("subject", $"layers/{alertEvent.LayerId}/features/{alertEvent.ObjectId}");
            writer.WriteString("datacontenttype", "application/json");
            writer.WriteString("honuaseverity", alertEvent.Severity.ToString().ToLowerInvariant());
            writer.WriteString("honuaruleid", alertEvent.RuleId.ToString(CultureInfo.InvariantCulture));
            WriteTraceContext(writer, Activity.Current);
            writer.WritePropertyName("data");
            writer.WriteRawValue(alertEvent.PayloadJson);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        return buffer.WrittenMemory;
    }

    // CloudEvents distributed-tracing extension, as the Azure SDK's CloudEvent sender adds it.
    private static void WriteTraceContext(Utf8JsonWriter writer, Activity? activity)
    {
        if (activity is not { IdFormat: ActivityIdFormat.W3C, Id: { } traceParent })
        {
            return;
        }

        writer.WriteString("traceparent", traceParent);
        if (!string.IsNullOrEmpty(activity.TraceStateString))
        {
            writer.WriteString("tracestate", activity.TraceStateString);
        }
    }
}
