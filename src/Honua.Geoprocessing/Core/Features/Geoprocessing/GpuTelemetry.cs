// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.ServiceDefaults;

namespace Honua.Geoprocessing;

internal static class GpuTelemetry
{
    public static readonly Histogram<double> ComputeSeconds = HonuaTelemetry.Meter.CreateHistogram<double>(
        "honua.gp.gpu.compute_seconds",
        unit: "s",
        description: "Wall-clock compute seconds recorded for terminal GPU geoprocessing jobs.");

    public static readonly Counter<long> RoutingDecisions = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.gp.gpu.routing_decisions",
        unit: "{decision}",
        description: "Count of raster/surface GPU routing decisions by process, selected runtime, and reason.");

    public static readonly Counter<long> FallbackToCpuTotal = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.gp.gpu.fallback_to_cpu_total",
        unit: "{fallback}",
        description: "Count of GPU-routed geoprocessing jobs that fell back to native CPU execution.");

    public static void RecordComputeSeconds(string processId, int gpuCount, double wallSeconds, string status)
    {
        if (wallSeconds < 0)
        {
            wallSeconds = 0;
        }

        ComputeSeconds.Record(
            wallSeconds,
            new KeyValuePair<string, object?>("process_id", processId),
            new KeyValuePair<string, object?>("gpu_count", gpuCount),
            new KeyValuePair<string, object?>("status", status));
    }

    public static void RecordRoutingDecision(string processId, string selectedRuntime, string routingReason)
    {
        RoutingDecisions.Add(
            1,
            new KeyValuePair<string, object?>("process_id", processId),
            new KeyValuePair<string, object?>("selected_runtime", selectedRuntime),
            new KeyValuePair<string, object?>("routing_reason", routingReason));
    }

    public static void RecordFallbackToCpu(string processId, string routingReason)
    {
        FallbackToCpuTotal.Add(
            1,
            new KeyValuePair<string, object?>("process_id", processId),
            new KeyValuePair<string, object?>("routing_reason", routingReason));
    }
}
