// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CacheLowHitRatio_EmitsFindingOnlyOnceMinimumLookupsMet()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        for (var i = 0; i < 4; i++) tracker.RecordOutcome("Tile", "hit");
        for (var i = 0; i < 16; i++) tracker.RecordOutcome("Tile", "miss");

        var options = new OpsFindingsOptions { CacheHitRatioMinLookups = 50, CacheHitRatioTarget = 0.5 };
        var belowMin = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker) { Options = options });
        Assert.DoesNotContain(await belowMin.EvaluateAsync(), f => f.Rule == OpsFindingsService.RuleCacheHitRatioLow);

        options.CacheHitRatioMinLookups = 20;
        var atMin = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker) { Options = options });
        var evaluation = await atMin.EvaluateWithEvidenceAsync();
        var finding = Assert.Single(evaluation.Findings, f => f.Rule == OpsFindingsService.RuleCacheHitRatioLow);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Equal("Tile", finding.Subject.WorkloadId);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out _));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CacheInvalidationLag_EmitsWarningAndEscalatesToCritical()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        var lagTracker = new CatalogRevisionLagTracker(clock, taskId: "ecs-task-1");
        lagTracker.RecordRevisionServed(1, clock.GetUtcNow());
        lagTracker.RecordInvalidationInitiated(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(45));

        var service = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker) { LagTracker = lagTracker });
        var warning = Assert.Single(await service.EvaluateAsync(), f => f.Rule == OpsFindingsService.RuleCacheInvalidationLag);
        Assert.Equal(OpsFindingSeverity.Warning, warning.Severity);
        Assert.Equal("ecs-task-1", warning.Subject.TargetId);

        clock.Advance(TimeSpan.FromSeconds(60));
        var critical = Assert.Single(await service.EvaluateAsync(), f => f.Rule == OpsFindingsService.RuleCacheInvalidationLag);
        Assert.Equal(OpsFindingSeverity.Critical, critical.Severity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CacheInProcessTtlExceedsCdn_EmitsOnlyWhenCdnConfigured()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        var outputTtl = new OutputCacheTtlOptions { MvtTile = TimeSpan.FromHours(1) };
        var sharedOptions = new SharedCacheOptions { Tile = new SharedCacheLifetime { MaxAgeSeconds = 60, SharedMaxAgeSeconds = 300 } };

        var noCdn = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker)
        {
            OutputTtl = outputTtl,
            SharedOptions = sharedOptions,
        });
        Assert.DoesNotContain(await noCdn.EvaluateAsync(), f => f.Rule == OpsFindingsService.RuleCacheInProcessTtlExceedsCdn);

        var withCdn = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker)
        {
            Runtime = new SharedCacheRuntimeContext(CdnConfigured: true, ReliabilityInFailureHoldOff: false),
            OutputTtl = outputTtl,
            SharedOptions = sharedOptions,
        });
        var findings = await withCdn.EvaluateAsync();
        var tileFinding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleCacheInProcessTtlExceedsCdn && f.Subject.WorkloadId == "Tile");
        Assert.Equal(OpsFindingSeverity.Warning, tileFinding.Severity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CachePurgeStormAndFailedPurges_EmitDistinctFindings()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        for (var i = 0; i < 12; i++)
        {
            tracker.RecordPurge(new CachePurgeEvent("all", "submitted", "admin"));
        }

        tracker.RecordPurge(new CachePurgeEvent("tags", "failed", "edit"));

        var service = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker)
        {
            Runtime = new SharedCacheRuntimeContext(CdnConfigured: true, ReliabilityInFailureHoldOff: true),
        });
        var findings = await service.EvaluateAsync();

        var storm = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleCachePurgeStorm);
        Assert.Equal(OpsFindingSeverity.Warning, storm.Severity);

        var failed = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleCachePurgeFailed);
        Assert.Equal(OpsFindingSeverity.Critical, failed.Severity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CacheVariantExplosionAndSecurityViolation_EmitExpectedFindings()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        for (ulong i = 1; i <= 70; i++)
        {
            tracker.RecordVariant(new CacheVariantSample("MetadataDocument", "/ogc/collections", i));
        }

        tracker.RecordSecurityViolation(new CacheSecurityViolationInput("credentialed-shared-cacheable", "/rest/services/sec/FeatureServer/0"));

        var service = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker));
        var evaluation = await service.EvaluateWithEvidenceAsync();

        var variantFinding = Assert.Single(evaluation.Findings, f => f.Rule == OpsFindingsService.RuleCacheVariantExplosion);
        Assert.Equal(OpsFindingSeverity.Warning, variantFinding.Severity);
        Assert.Equal("/ogc/collections", variantFinding.Subject.WorkloadId);

        var securityFinding = Assert.Single(evaluation.Findings, f => f.Rule == OpsFindingsService.RuleCacheSecurityViolation);
        Assert.Equal(OpsFindingSeverity.Critical, securityFinding.Severity);
        Assert.Equal("credentialed-shared-cacheable", securityFinding.Subject.TargetId);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, securityFinding, out _));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_HealthyCacheSignals_EmitsZeroCacheFindings()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var tracker = new SharedCacheObservabilityTracker(clock);
        var lagTracker = new CatalogRevisionLagTracker(clock, taskId: "healthy-task");
        lagTracker.RecordRevisionServed(1, clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(1));
        lagTracker.RecordRevisionServed(2, clock.GetUtcNow());

        for (var i = 0; i < 250; i++) tracker.RecordOutcome("Tile", "hit");
        for (var i = 0; i < 10; i++) tracker.RecordOutcome("Tile", "miss");

        var service = CreateCacheFindingsService(new CacheFindingsTestSetup(clock, tracker) { LagTracker = lagTracker });
        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule.StartsWith("cache-", StringComparison.Ordinal));
    }

    private static OpsFindingsService CreateCacheFindingsService(CacheFindingsTestSetup setup)
    {
        var effectiveLagTracker = setup.LagTracker ?? new CatalogRevisionLagTracker(setup.Clock, taskId: "test-task");
        var signal = new FakeCacheObservabilitySignal(now => new OpsCacheObservabilitySnapshot
        {
            Shared = setup.Tracker.GetSnapshot(setup.Runtime),
            RevisionLag = effectiveLagTracker.GetSnapshot(now, TimeSpan.FromMinutes(15)),
            ConfiguredTtlMismatches = setup.Runtime.CdnConfigured
                ? LiveOpsCacheObservabilitySignal.AuditConfiguredTtls(now, setup.OutputTtl, setup.SharedOptions)
                : [],
        });

        return new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(setup.Options ?? new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals
            {
                CacheObservability = signal,
                TimeProvider = setup.Clock,
            });
    }

    private sealed record CacheFindingsTestSetup(TimeProvider Clock, SharedCacheObservabilityTracker Tracker)
    {
        public CatalogRevisionLagTracker? LagTracker { get; init; }
        public OpsFindingsOptions? Options { get; init; }
        public SharedCacheRuntimeContext Runtime { get; init; }
        public OutputCacheTtlOptions? OutputTtl { get; init; }
        public SharedCacheOptions? SharedOptions { get; init; }
    }

    private sealed class FakeCacheObservabilitySignal(Func<DateTimeOffset, OpsCacheObservabilitySnapshot> snapshotFactory)
        : IOpsCacheObservabilitySignal
    {
        public OpsCacheObservabilitySnapshot GetSnapshot(DateTimeOffset now) => snapshotFactory(now);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
