// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsHealthRollupSamplerTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void HistoryQuery_DefaultsToOneMinuteWindow()
    {
        OpsHealthHistoryQuery.TryParse(window: null, resolution: null, perReplica: false, out var error, out var query)
            .Should().BeTrue();
        error.Should().BeNull();
        query.Tier.Should().Be(OpsHealthRollupTier.OneMinute);
        query.Window.Should().Be(TimeSpan.FromHours(1));
        query.PerReplica.Should().BeFalse();
    }

    [Theory]
    [InlineData("1m", OpsHealthRollupTier.OneMinute)]
    [InlineData("5m", OpsHealthRollupTier.FiveMinute)]
    [InlineData("1h", OpsHealthRollupTier.Hourly)]
    [Operation(Operations.TestInfrastructure)]
    public void HistoryQuery_ParsesResolution(string resolution, OpsHealthRollupTier expected)
    {
        OpsHealthHistoryQuery.TryParse("2h", resolution, perReplica: true, out _, out var query).Should().BeTrue();
        query.Tier.Should().Be(expected);
        query.PerReplica.Should().BeTrue();
    }

    [Fact]
    [Operation(Operations.TestInfrastructure)]
    public void HistoryQuery_ClampsWindowToTierRetentionCap()
    {
        // 1-minute tier is retained 24h, so a 90d request is clamped down.
        OpsHealthHistoryQuery.TryParse("90d", "1m", perReplica: false, out _, out var query).Should().BeTrue();
        query.Window.Should().Be(TimeSpan.FromHours(24));
    }

    [Theory]
    [InlineData("13m")]
    [InlineData("nonsense")]
    [Operation(Operations.TestInfrastructure)]
    public void HistoryQuery_RejectsUnsupportedResolution(string resolution)
    {
        OpsHealthHistoryQuery.TryParse("1h", resolution, perReplica: false, out var error, out _).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("0h")]
    [InlineData("abc")]
    [InlineData("10")]
    [Operation(Operations.TestInfrastructure)]
    public void HistoryQuery_RejectsInvalidWindow(string window)
    {
        OpsHealthHistoryQuery.TryParse(window, "1m", perReplica: false, out var error, out _).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void SamplerCapture_FromTelemetry_HasBoundedOverhead()
    {
        const int capacity = 4096;
        const int totalRecorded = 5000;
        const long fakeTick = 1_000_000L;

        var aggregator = new ServingLatencyAggregator(
            TimeSpan.FromMinutes(5),
            samplesPerProtocol: capacity,
            timestampProvider: () => fakeTick);
        RecordSamples(aggregator, totalRecorded);

        var snapshot = aggregator.GetSnapshot();
        var latency = ShapeLatencyPoints(snapshot);

        snapshot.IdleProtocols.Should().BeEmpty();
        var protocolSnapshot = snapshot.Protocols.Should().ContainSingle(
            p => p.Protocol == HonuaTelemetry.Protocols.FeatureServer).Subject;
        protocolSnapshot.TotalRecordedSinceReset.Should().Be(totalRecorded);
        protocolSnapshot.OverwrittenSampleCount.Should().Be(totalRecorded - capacity);
        protocolSnapshot.RetentionCapacity.Should().Be(capacity);

        var point = latency.Should().ContainSingle(
            p => p.Protocol == HonuaTelemetry.Protocols.FeatureServer).Subject;
        point.RequestCount.Should().Be(capacity);
        point.ErrorCount.Should().Be(81);
        point.P50Ms.Should().BeLessThanOrEqualTo(point.P95Ms);
        point.P95Ms.Should().BeLessThanOrEqualTo(point.P99Ms);
        point.P99Ms.Should().BeLessThanOrEqualTo(point.MaxMs);
        point.MaxMs.Should().Be(44);
        point.Distribution.Should().NotBeNull();
    }

    private static void RecordSamples(ServingLatencyAggregator aggregator, int count)
    {
        for (var i = 0; i < count; i++)
        {
            aggregator.Record(
                HonuaTelemetry.Protocols.FeatureServer,
                durationMs: 5 + (i % 40),
                statusCode: i % 50 == 0 ? 500 : 200);
        }
    }

    private static List<OpsHealthLatencyPoint> ShapeLatencyPoints(ServingLatencySnapshot snapshot) =>
        snapshot.Protocols
            .Select(p => new OpsHealthLatencyPoint
            {
                Protocol = p.Protocol,
                RequestCount = p.RequestCount,
                ErrorCount = p.ErrorCount,
                P50Ms = p.P50Ms,
                P95Ms = p.P95Ms,
                P99Ms = p.P99Ms,
                MaxMs = p.MaxMs,
                Distribution = p.Distribution,
            })
            .ToList();
}
