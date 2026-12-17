// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Caching;

[Collection("Unit")]
public sealed class CacheObservabilityTelemetryTests
{
    [UnitTest]
    public void CatalogRevisionLagTracker_WhenRevisionAdvances_EmitsRevisionAndLagMetrics()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new CatalogRevisionLagTracker(clock, taskId: "task-alpha");
        using var revisionListener = MetricCollector<long>.For("honua_cache_catalog_revision");
        using var lagListener = MetricCollector<double>.For("honua_cache_invalidation_lag_seconds");

        tracker.RecordRevisionServed(10, clock.GetUtcNow());
        tracker.RecordInvalidationInitiated(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(12));
        tracker.RecordRevisionServed(11, clock.GetUtcNow());

        var snapshot = tracker.GetSnapshot(clock.GetUtcNow(), TimeSpan.FromMinutes(15));
        snapshot.TaskId.Should().Be("task-alpha");
        snapshot.CurrentRevision.Should().Be(11);
        snapshot.MaxObservedLag.Should().Be(TimeSpan.FromSeconds(12));
        snapshot.PendingLag.Should().Be(TimeSpan.Zero);
        snapshot.SampleCount.Should().Be(1);

        revisionListener.Values.Should().Contain(11);
        lagListener.Values.Should().Contain(v => v >= 11.9 && v <= 12.1);
    }

    [UnitTest]
    public void CatalogRevisionLagTracker_WhenInvalidationRemainsPending_ReportsLivePendingLag()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new CatalogRevisionLagTracker(clock, taskId: "task-beta");

        tracker.RecordRevisionServed(5, clock.GetUtcNow());
        tracker.RecordInvalidationInitiated(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(45));

        var snapshot = tracker.GetSnapshot(clock.GetUtcNow(), TimeSpan.FromMinutes(15));
        snapshot.CurrentRevision.Should().Be(5);
        snapshot.PendingLag.Should().Be(TimeSpan.FromSeconds(45));
        snapshot.EffectiveLag.Should().Be(TimeSpan.FromSeconds(45));
    }

    [UnitTest]
    public void CatalogRevisionLagTracker_WhenUnchangedRevisionReloadsAfterInvalidation_ClearsPendingLag()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new CatalogRevisionLagTracker(clock, taskId: "task-gamma");
        var originalGeneratedAt = clock.GetUtcNow();

        tracker.RecordRevisionServed(5, originalGeneratedAt);
        clock.Advance(TimeSpan.FromSeconds(10));
        tracker.RecordInvalidationInitiated(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(3));
        tracker.RecordRevisionServed(new CatalogRevisionObservation
        {
            Revision = 5,
            GeneratedAt = originalGeneratedAt,
            LoadedAt = clock.GetUtcNow(),
        });

        var snapshot = tracker.GetSnapshot(clock.GetUtcNow(), TimeSpan.FromMinutes(15));
        snapshot.PendingLag.Should().Be(TimeSpan.Zero);
        snapshot.MaxObservedLag.Should().Be(TimeSpan.FromSeconds(3));
        snapshot.SampleCount.Should().Be(1);
    }

    [UnitTest]
    public void SharedCacheObservabilityTracker_RecordVariant_EmitsMetricAndBoundsDistinctVariants()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        using var variantListener = MetricCollector<long>.For("honua_shared_cache_key_variants");

        var first = tracker.RecordVariant(new CacheVariantSample("Tile", "/tiles/{layerId}/{z}/{x}/{y}.mvt", 101UL));
        var duplicate = tracker.RecordVariant(new CacheVariantSample("Tile", "/tiles/{layerId}/{z}/{x}/{y}.mvt", 101UL));
        var second = tracker.RecordVariant(new CacheVariantSample("Tile", "/tiles/{layerId}/{z}/{x}/{y}.mvt", 202UL));

        first.Should().Be(1);
        duplicate.Should().Be(1);
        second.Should().Be(2);

        variantListener.Values.Should().Contain(1);
        variantListener.Values.Should().Contain(2);

        var snapshot = tracker.GetSnapshot(new SharedCacheRuntimeContext { CdnConfigured = true });
        snapshot.KeyVariants.Should().ContainSingle(item =>
            item.CacheClass == "Tile"
            && item.LogicalKey == "/tiles/{layerId}/{z}/{x}/{y}.mvt"
            && item.VariantCount == 2);
    }

    [UnitTest]
    public void SharedCacheObservabilityTracker_RecordPurgeAndSecurityViolations_SummarizesRollingWindow()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        using var securityListener = MetricCollector<long>.For("honua_shared_cache_security_violations_total");

        tracker.RecordPurge(new CachePurgeEvent("all", "submitted", "admin"));
        tracker.RecordPurge(new CachePurgeEvent("tags", "failed", "edit"));
        tracker.RecordSecurityViolation(new CacheSecurityViolationInput("credentialed-shared-cacheable", "/rest/services/private/FeatureServer/0"));

        var snapshot = tracker.GetSnapshot(new SharedCacheRuntimeContext { CdnConfigured = true, ReliabilityInFailureHoldOff = true });
        snapshot.Purges.WildcardPurgesLastHour.Should().Be(1);
        snapshot.Purges.FailedPurgesLastHour.Should().Be(1);
        snapshot.Purges.ReliabilityInFailureHoldOff.Should().BeTrue();
        snapshot.SecurityViolations.Should().ContainSingle(v =>
            v.Reason == "credentialed-shared-cacheable" && v.Count == 1);
        securityListener.Values.Should().Contain(1);

        clock.Advance(TimeSpan.FromHours(2));
        var expired = tracker.GetSnapshot(new SharedCacheRuntimeContext { CdnConfigured = true });
        expired.Purges.TotalPurgesLastHour.Should().Be(0);
        expired.SecurityViolations.Should().BeEmpty();
    }

    private sealed class MetricCollector<T> : IDisposable
        where T : struct
    {
        private readonly MeterListener _listener = new();
        public ConcurrentBag<T> Values { get; } = [];

        public static MetricCollector<T> For(string instrumentName)
        {
            var collector = new MetricCollector<T>();
            collector._listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Honua" && instrument.Name == instrumentName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            collector._listener.SetMeasurementEventCallback<T>((_, measurement, _, _) => collector.Values.Add(measurement));
            collector._listener.Start();
            return collector;
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
