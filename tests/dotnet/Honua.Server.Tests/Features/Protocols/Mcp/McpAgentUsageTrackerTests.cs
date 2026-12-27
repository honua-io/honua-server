// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Metadata)]
public sealed class McpAgentUsageTrackerTests
{
    [UnitTest]
    public void Record_DefaultOptions_ExcludesIntentAndRanksTopLayersByRequestsAndRefusals()
    {
        var tracker = new McpAgentUsageTracker();

        tracker.Record(Usage("parcels", "query_features", 1200) with { Intent = "find zoning parcels" });
        tracker.Record(Usage("parcels", "query_features", 800) with { ErrorCode = "unauthorized" });
        tracker.Record(Usage("hydrants", "create_feature", 0) with { ErrorCode = "capability_undeclared" });
        tracker.Record(Usage("hydrants", "create_feature", 0) with { ErrorCode = "capability_undeclared" });

        var snapshot = tracker.Snapshot(TimeSpan.FromMinutes(30), limit: 5);

        snapshot.IntentCaptureEnabled.Should().BeFalse();
        snapshot.TopByRequests.Select(item => item.LayerKey).Should().Equal("hydrants", "parcels");
        snapshot.TopByRequests.Should().AllSatisfy(item => item.IntentSamples.Should().BeEmpty());
        snapshot.TopByRefusals[0].LayerKey.Should().Be("hydrants");
        snapshot.TopByRefusals[0].ToolName.Should().Be("create_feature");
        snapshot.TopByRefusals[0].CapabilityRefusals.Should().Be(2);
        snapshot.TopByRefusals[1].AuthRefusals.Should().Be(1);
        snapshot.TopByRefusals[1].BytesReturned.Should().Be(2000);
    }

    [UnitTest]
    public void Record_IntentCaptureEnabled_SanitizesAndBoundsIntentText()
    {
        var options = Options.Create(new McpAgentUsageOptions
        {
            CaptureAgentIntent = true,
            MaxIntentLength = 20,
        });
        var tracker = new McpAgentUsageTracker(options);

        tracker.Record(Usage("roads", "query_features", 64) with { Intent = "find\nmain\tstreet closures beyond twenty chars" });

        var item = tracker.Snapshot().TopByRequests.Single();
        item.IntentSamples.Should().ContainSingle();
        item.IntentSamples[0].Length.Should().BeLessThanOrEqualTo(20);
        item.IntentSamples[0].Should().NotContain("\n").And.NotContain("\t");
    }

    [UnitTest]
    public void Record_EmitsOnlyBoundedMetricTagsWithoutLayerOrIntent()
    {
        var recordedTags = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == HonuaTelemetry.Meter.Name
                && instrument.Name.StartsWith("honua.mcp.agent.usage.", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                recordedTags.Add(tag.Key);
            }
        });
        listener.Start();

        var tracker = new McpAgentUsageTracker(Options.Create(new McpAgentUsageOptions { CaptureAgentIntent = true }));
        tracker.Record(Usage("sensitive-layer-id-123", "query_features", 512) with { Intent = "secret intent" });

        string[] allowed = ["tool", "protocol_family", "outcome", "refusal_class"];
        recordedTags.Should().NotBeEmpty();
        recordedTags.Should().AllSatisfy(key => allowed.Should().Contain(key));
    }

    [UnitTest]
    public void Record_BucketCapReached_DropsNewBucketsAndTracksCount()
    {
        var tracker = new McpAgentUsageTracker(Options.Create(new McpAgentUsageOptions { MaxTrackedBuckets = 1 }));

        tracker.Record(Usage("layer-a", "query_features", 10));
        tracker.Record(Usage("layer-b", "query_features", 10));

        var snapshot = tracker.Snapshot();
        snapshot.TopByRequests.Should().ContainSingle(item => item.LayerKey == "layer-a");
        snapshot.DroppedBuckets.Should().Be(1);
    }

    [UnitTest]
    public void ExtractLayerKey_ReadsKnownKeysAndServiceLayerComposite()
    {
        using var layerDoc = JsonDocument.Parse("{\"layerId\":\"zoning\"}");
        using var mapToolDoc = JsonDocument.Parse("{\"serviceId\":\"municipal\",\"serviceLayerIndex\":3}");
        using var emptyDoc = JsonDocument.Parse("{\"where\":\"1=1\"}");

        McpAgentUsageTracker.ExtractLayerKey(layerDoc.RootElement).Should().Be("zoning");
        McpAgentUsageTracker.ExtractLayerKey(mapToolDoc.RootElement).Should().Be("municipal:3");
        McpAgentUsageTracker.ExtractLayerKey(emptyDoc.RootElement).Should().Be(McpAgentUsageTracker.UnscopedLayerKey);
        McpAgentUsageTracker.ExtractLayerKey(null).Should().Be(McpAgentUsageTracker.UnscopedLayerKey);
    }

    [UnitTest]
    public void ExtractLayerKeyAndIntent_WithUnpairedSurrogate_ReturnsSafeFallback()
    {
        using var layerDoc = JsonDocument.Parse("{\"layerId\":\"\\ud800\"}");
        using var intentDoc = JsonDocument.Parse("{\"intent\":\"\\ud800\"}");

        McpAgentUsageTracker.ExtractLayerKey(layerDoc.RootElement).Should().Be(McpAgentUsageTracker.UnscopedLayerKey);
        McpAgentUsageTracker.ExtractIntentHint(intentDoc.RootElement).Should().BeNull();
    }

    [UnitTest]
    public void Record_MoreThan512EventsInWindow_PreservesExactTotals()
    {
        var tracker = new McpAgentUsageTracker();

        for (var i = 0; i < 600; i++)
        {
            var usage = Usage("parcels", "query_features", 10) with
            {
                ErrorCode = i == 0 ? "capability_undeclared" : null
            };
            tracker.Record(usage);
        }

        var item = tracker.Snapshot(TimeSpan.FromMinutes(30)).TopByRequests.Single();
        item.Requests.Should().Be(600);
        item.BytesReturned.Should().Be(6000);
        item.CapabilityRefusals.Should().Be(1);
    }

    [UnitTest]
    public void Snapshot_ShortWindow_DoesNotEvictHistoryForLongerWindow()
    {
        var now = DateTimeOffset.Parse("2026-12-20T05:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var clock = new FixedTimeProvider(now);
        var tracker = new McpAgentUsageTracker(timeProvider: clock);

        tracker.Record(Usage("parcels", "query_features", 50) with { ObservedAt = now.AddMinutes(-10) });

        tracker.Snapshot(TimeSpan.FromMinutes(1)).TopByRequests.Should().BeEmpty();
        tracker.Snapshot(TimeSpan.FromMinutes(60)).TopByRequests.Should().ContainSingle(item => item.Requests == 1);
    }

    [UnitTest]
    public void Record_ExpiredBucketReclaimedBeforeDroppingNewKey()
    {
        var now = DateTimeOffset.Parse("2026-12-20T05:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var clock = new FixedTimeProvider(now);
        var options = Options.Create(new McpAgentUsageOptions
        {
            MaxTrackedBuckets = 1,
            DefaultWindowMinutes = 10,
            MaxRetentionMinutes = 10,
        });
        var tracker = new McpAgentUsageTracker(options, clock);

        tracker.Record(Usage("old-layer", "query_features", 10) with { ObservedAt = now.AddMinutes(-20) });
        tracker.Record(Usage("new-layer", "query_features", 20) with { ObservedAt = now });

        var snapshot = tracker.Snapshot(TimeSpan.FromMinutes(10));
        snapshot.DroppedBuckets.Should().Be(0);
        snapshot.TopByRequests.Should().ContainSingle(item => item.LayerKey == "new-layer");
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(8)]
    public void Record_IntentSampleLimit_RespectsConfiguredCap(int cap)
    {
        var options = Options.Create(new McpAgentUsageOptions
        {
            CaptureAgentIntent = true,
            MaxIntentSamplesPerBucket = cap,
        });
        var tracker = new McpAgentUsageTracker(options);

        for (var i = 0; i < 10; i++)
        {
            tracker.Record(Usage("roads", "query_features", 1) with { Intent = $"intent {i}" });
        }

        tracker.Snapshot().TopByRequests.Single().IntentSamples.Should().HaveCount(cap);
    }

    [UnitTheory]
    [InlineData(null, "none")]
    [InlineData("unauthorized", "auth")]
    [InlineData("unauthenticated", "auth")]
    [InlineData("permission_denied", "auth")]
    [InlineData("insufficient_scope", "auth")]
    [InlineData("forbidden_access", "auth")]
    [InlineData("capability_undeclared", "capability")]
    [InlineData("unsupported_operation", "capability")]
    [InlineData("invalid_argument", "validation")]
    [InlineData("internal_error", "other")]
    public void ClassifyRefusal_MapsKnownErrorClasses(string? code, string expected)
    {
        var classified = McpAgentUsageTracker.ClassifyRefusal(code);
        McpAgentUsageTracker.RefusalValue(classified).Should().Be(expected);
    }

    [UnitTest]
    public void AddMcpAgentUsage_NoInstallSetting_LeavesIntentCaptureOff()
        => SnapshotFromInstallSettings(captureSetting: null).IntentCaptureEnabled.Should().BeFalse();

    [UnitTest]
    public void AddMcpAgentUsage_InstallSettingOn_CapturesIntentForConfiguredWindow()
    {
        var snapshot = SnapshotFromInstallSettings(captureSetting: "true");

        snapshot.IntentCaptureEnabled.Should().BeTrue();
        snapshot.Window.Should().Be(TimeSpan.FromMinutes(15));
    }

    private static McpAgentUsageSnapshot SnapshotFromInstallSettings(string? captureSetting)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mcp:AgentUsage:CaptureAgentIntent"] = captureSetting,
                ["Mcp:AgentUsage:DefaultWindowMinutes"] = "15",
            })
            .Build();
        using var provider = new ServiceCollection().AddMcpAgentUsage(configuration).BuildServiceProvider();
        return provider.GetRequiredService<McpAgentUsageTracker>().Snapshot();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static McpAgentUsageEvent Usage(string layerKey, string toolName, long bytes) => new()
    {
        LayerKey = layerKey,
        ToolName = toolName,
        BytesReturned = bytes,
    };
}
