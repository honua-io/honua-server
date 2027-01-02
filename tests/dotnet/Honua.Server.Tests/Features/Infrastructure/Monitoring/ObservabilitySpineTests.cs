// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Collection("HonuaTelemetry")]
public sealed class ObservabilitySpineTests
{
    private const string HonuaMeterName = "Honua";

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordServingRequest_EmitsHistogram_WithProtocolOperationStatusClass()
    {
        var samples = new List<(double Value, Dictionary<string, object?> Tags)>();

        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == HonuaMeterName
                    && instrument.Name == "honua_serving_request_duration_ms")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
                samples.Add((value, TagsToDictionary(tags))));
            listener.Start();

            HonuaTelemetry.RecordServingRequest(
                HonuaTelemetry.Protocols.FeatureServer, "query", statusCode: 200, durationMs: 42.5);
        }

        var sample = Assert.Single(samples);
        Assert.Equal(42.5, sample.Value);
        Assert.Equal("FeatureServer", sample.Tags[HonuaTelemetry.Tags.Protocol]);
        Assert.Equal("query", sample.Tags[HonuaTelemetry.Tags.Operation]);
        Assert.Equal("2xx", sample.Tags["status_class"]);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordServingRequest_MissingProtocolOrNegativeDuration_IsSkipped()
    {
        var count = 0;

        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == HonuaMeterName
                    && instrument.Name == "honua_serving_request_duration_ms")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref count));
            listener.Start();

            HonuaTelemetry.RecordServingRequest(protocol: "", operation: "query", statusCode: 200, durationMs: 10);
            HonuaTelemetry.RecordServingRequest(
                HonuaTelemetry.Protocols.FeatureServer, "query", statusCode: 200, durationMs: -1);
        }

        Assert.Equal(0, count);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ComputeQueueDepth_BucketsActiveJobs_ByStatusAndBackend_IgnoringTerminal()
    {
        var jobs = new List<ExecutionJobRecord>
        {
            Job(ExecutionJobStatus.Queued, "aws-batch"),
            Job(ExecutionJobStatus.Queued, "aws-batch"),
            Job(ExecutionJobStatus.Running, "aws-batch"),
            Job(ExecutionJobStatus.Provisioning, "local"),
            Job(ExecutionJobStatus.Succeeded, "aws-batch"),
            Job(ExecutionJobStatus.Failed, "local"),
        };

        var snapshot = ControlPlaneTelemetry.ComputeQueueDepth(jobs);

        Assert.Equal(3, snapshot.Count);
        Assert.Equal(2, EntryCount(snapshot, "Queued", "aws-batch"));
        Assert.Equal(1, EntryCount(snapshot, "Running", "aws-batch"));
        Assert.Equal(1, EntryCount(snapshot, "Provisioning", "local"));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ExecutionQueueDepthGauge_ObservesSnapshot_WithStatusAndBackendTags()
    {
        var jobs = new List<ExecutionJobRecord>
        {
            Job(ExecutionJobStatus.Queued, "aws-batch"),
            Job(ExecutionJobStatus.Running, "local"),
        };

        var measurements = new List<(int Value, Dictionary<string, object?> Tags)>();

        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == HonuaMeterName
                    && instrument.Name == "honua.execution.queue.depth")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
                measurements.Add((value, TagsToDictionary(tags))));
            listener.Start();

            ControlPlaneTelemetry.UpdateQueueDepth(ControlPlaneTelemetry.ComputeQueueDepth(jobs));
            listener.RecordObservableInstruments();
        }

        Assert.Equal(2, measurements.Count);
        Assert.Contains(measurements, m =>
            (int)m.Value == 1
            && Equals(m.Tags[ControlPlaneTelemetry.Tags.ExecutionJobStatus], "Queued")
            && Equals(m.Tags[ControlPlaneTelemetry.Tags.Backend], "aws-batch"));
        Assert.Contains(measurements, m =>
            (int)m.Value == 1
            && Equals(m.Tags[ControlPlaneTelemetry.Tags.ExecutionJobStatus], "Running")
            && Equals(m.Tags[ControlPlaneTelemetry.Tags.Backend], "local"));

        // Reset shared static snapshot so a later observation does not leak into other tests.
        ControlPlaneTelemetry.UpdateQueueDepth(Array.Empty<ExecutionQueueDepthEntry>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void CuratedDashboards_AreWellFormedJson_WithRequiredFields()
    {
        var dashboardsDir = FindMonitoringDashboardsDirectory();
        string[] curated =
        [
            "honua-serving-overview.json",
            "honua-gp-jobs-overview.json",
            "honua-ops-alerts-overview.json",
            "honua-scene-operations.json",
        ];

        foreach (var name in curated)
        {
            var path = Path.Join(dashboardsDir, name);
            Assert.True(File.Exists(path), $"Curated dashboard missing: {path}");

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;

            Assert.Equal(JsonValueKind.Object, root.ValueKind);
            Assert.True(root.TryGetProperty("uid", out var uid) && !string.IsNullOrWhiteSpace(uid.GetString()),
                $"{name} must declare a non-empty uid.");
            Assert.True(root.TryGetProperty("title", out var title) && !string.IsNullOrWhiteSpace(title.GetString()),
                $"{name} must declare a non-empty title.");
            Assert.True(root.TryGetProperty("panels", out var panels) && panels.ValueKind == JsonValueKind.Array,
                $"{name} must declare a panels array.");
            Assert.True(panels.GetArrayLength() > 0, $"{name} must declare at least one panel.");
        }

        // Every dashboard JSON in the provisioning folder must at least parse, so a malformed
        // asset fails CI instead of silently breaking Grafana provisioning at deploy time.
        foreach (var path in Directory.EnumerateFiles(dashboardsDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var exception = Record.Exception(() => JsonDocument.Parse(File.ReadAllText(path)).Dispose());
            Assert.True(exception is null, $"Malformed dashboard JSON: {path} ({exception?.Message})");
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AlertsOverviewDashboard_DispatchRatePanel_SeparatesSucceededAndFailedTargetsByChannel()
    {
        var path = Path.Join(FindMonitoringDashboardsDirectory(), "honua-ops-alerts-overview.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var panel = document.RootElement
            .GetProperty("panels")
            .EnumerateArray()
            .Single(p => p.GetProperty("id").GetInt32() == 4);

        var targets = panel.GetProperty("targets").EnumerateArray().ToArray();
        Assert.Equal(2, targets.Length);

        var succeeded = targets.Single(t =>
            t.GetProperty("expr").GetString()!.Contains("honua_alerts_deliveries_succeeded_total", StringComparison.Ordinal));
        var failed = targets.Single(t =>
            t.GetProperty("expr").GetString()!.Contains("honua_alerts_deliveries_failed_total", StringComparison.Ordinal));

        Assert.NotEqual(succeeded.GetProperty("refId").GetString(), failed.GetProperty("refId").GetString());

        foreach (var target in targets)
        {
            var expr = target.GetProperty("expr").GetString()!;
            var legend = target.GetProperty("legendFormat").GetString()!;
            Assert.DoesNotContain(" or ", expr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{{outcome}}", legend, StringComparison.Ordinal);
            Assert.Contains("{{channel}}", legend, StringComparison.Ordinal);
        }

        Assert.Contains("succeeded", succeeded.GetProperty("legendFormat").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", failed.GetProperty("legendFormat").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void FeatureEditsAndSlowTracesDashboards_UseOnlyProductionEmittedWfsMetrics()
    {
        var activeEditsTargets = ReadPanelTargetExpressions(
            "honua-feature-edits.json",
            panel => panel.GetProperty("id").GetInt32() != 7);
        Assert.NotEmpty(activeEditsTargets);
        foreach (var expr in activeEditsTargets)
        {
            Assert.DoesNotContain("wfs20_", expr, StringComparison.Ordinal);
            Assert.DoesNotContain("honua_transaction_", expr, StringComparison.Ordinal);
            Assert.DoesNotContain("honua_operation_duration_ms", expr, StringComparison.Ordinal);
            Assert.True(
                expr.Contains("honua_serving_request_duration_ms", StringComparison.Ordinal)
                || expr.Contains("honua_http_active_requests", StringComparison.Ordinal),
                $"Unexpected metric in honua-feature-edits.json: {expr}");
        }

        var wfsPanelTargets = ReadPanelTargetExpressions(
            "honua-slow-traces.json",
            panel => panel.GetProperty("id").GetInt32() == 3);
        Assert.NotEmpty(wfsPanelTargets);
        foreach (var expr in wfsPanelTargets)
        {
            Assert.DoesNotContain("wfs20_", expr, StringComparison.Ordinal);
            Assert.DoesNotContain("honua_transaction_", expr, StringComparison.Ordinal);
            Assert.Contains("honua_serving_request_duration_ms_bucket", expr, StringComparison.Ordinal);
        }
    }

    private static string[] ReadPanelTargetExpressions(string dashboardFile, Func<JsonElement, bool> panelFilter)
    {
        var path = Path.Join(FindMonitoringDashboardsDirectory(), dashboardFile);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement
            .GetProperty("panels")
            .EnumerateArray()
            .Where(panelFilter)
            .SelectMany(panel => panel.GetProperty("targets").EnumerateArray())
            .Select(target => target.GetProperty("expr").GetString()!)
            .ToArray();
    }

    private static int EntryCount(IReadOnlyList<ExecutionQueueDepthEntry> snapshot, string status, string backend)
    {
        foreach (var entry in snapshot.Where(e => e.Status == status && e.Backend == backend))
        {
            return entry.Count;
        }

        return 0;
    }

    private static ExecutionJobRecord Job(ExecutionJobStatus status, string backend)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = Guid.NewGuid().ToString("N"),
            Status = status,
            CreatedAt = now.AddMinutes(-5),
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = backend,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test-workload"
            }
        };
    }

    private static string FindMonitoringDashboardsDirectory()
    {
        var starts = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        for (var i = 0; i < starts.Length; i++)
        {
            var directory = new DirectoryInfo(starts[i]);
            while (directory is not null)
            {
                var candidate = Path.Join(
                    directory.FullName, "docker", "monitoring", "grafana", "dashboards");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate docker/monitoring/grafana/dashboards from the test execution directory.");
    }

    private static Dictionary<string, object?> TagsToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dictionary = new Dictionary<string, object?>(tags.Length);
        foreach (var tag in tags)
        {
            dictionary[tag.Key] = tag.Value;
        }

        return dictionary;
    }
}
