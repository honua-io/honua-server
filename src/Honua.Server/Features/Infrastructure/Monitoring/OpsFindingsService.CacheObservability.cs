// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleCacheHitRatioLow = "cache-hit-ratio-low";
    internal const string RuleCacheInvalidationLag = "cache-invalidation-lag";
    internal const string RuleCacheInProcessTtlExceedsCdn = "cache-inprocess-ttl-exceeds-cdn";
    internal const string RuleCachePurgeStorm = "cache-purge-storm";
    internal const string RuleCachePurgeFailed = "cache-purge-failed";
    internal const string RuleCacheVariantExplosion = "cache-variant-explosion";
    internal const string RuleCacheSecurityViolation = "cache-security-violation";

    private readonly IOpsCacheObservabilitySignal? _cacheObservability;

    private async Task<EvidenceSourceEnvelope?> EvaluateCacheSignalsAsync(
        CacheEvaluationContext context,
        CancellationToken cancellationToken)
    {
        await EvaluateCdnPurgeBudgetAsync(context.Now, context.Findings, cancellationToken).ConfigureAwait(false);
        if (_cacheObservability is null)
        {
            return null;
        }

        var snapshot = _cacheObservability.GetSnapshot(context.Now);
        EvaluateCacheHitRatio(context, snapshot.Shared);
        EvaluateCacheInvalidationLag(context, snapshot);
        EvaluateCacheInProcessTtlMismatch(context, snapshot);
        EvaluateCachePurgeStorm(context, snapshot.Shared.Purges);
        EvaluateCachePurgeFailures(context, snapshot.Shared.Purges);
        EvaluateCacheVariantExplosion(context, snapshot.Shared);
        EvaluateCacheSecurityViolations(context, snapshot.Shared);

        return EvidencePostureFactory.Complete(
            EvidencePostureVocabulary.SourceIds.FindingsCacheObservability,
            EvidencePostureVocabulary.BackendKinds.InProcess,
            "cache-observability",
            context.Now,
            SignalValidity);
    }

    private static void EvaluateCacheHitRatio(CacheEvaluationContext context, SharedCacheObservabilitySnapshot shared)
    {
        var minLookups = context.Options.CacheHitRatioMinLookups;
        var target = context.Options.CacheHitRatioTarget;
        foreach (var routeClass in shared.RouteClasses.OrderBy(static item => item.CacheClass, StringComparer.Ordinal))
        {
            if (routeClass.Lookups < minLookups || routeClass.HitRatio >= target)
            {
                continue;
            }

            var subject = new OpsFindingSubject { TargetId = "cache", WorkloadId = routeClass.CacheClass };
            var ratioPct = routeClass.HitRatio.ToString("P1", CultureInfo.InvariantCulture);
            var targetPct = target.ToString("P0", CultureInfo.InvariantCulture);
            context.Findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleCacheHitRatioLow, subject),
                Rule = RuleCacheHitRatioLow,
                Severity = OpsFindingSeverity.Warning,
                Title = $"Cache hit ratio is below target for {routeClass.CacheClass}",
                Explanation =
                    $"Origin cache hit ratio for route class '{routeClass.CacheClass}' is {ratioPct} " +
                    $"({routeClass.Hits} hits, {routeClass.Misses} misses across {routeClass.Lookups} lookups), " +
                    $"below the target of {targetPct}. Check cache key variation, TTL alignment, and purge frequency.",
                DetectedAt = context.Now,
                Subject = subject,
                EvidenceRefs =
                [
                    "metric:honua_shared_cache_output_requests_total",
                    "GET /api/v1/admin/operations/cache/statistics",
                ],
            });
        }
    }

    private static void EvaluateCacheInvalidationLag(CacheEvaluationContext context, OpsCacheObservabilitySnapshot snapshot)
    {
        var threshold = TimeSpan.FromSeconds(context.Options.CacheInvalidationLagThresholdSeconds);
        var lag = snapshot.RevisionLag.EffectiveLag;
        if (lag <= threshold)
        {
            return;
        }

        var subject = new OpsFindingSubject { TargetId = snapshot.RevisionLag.TaskId, WorkloadId = "catalog-revision" };
        var severity = lag >= threshold * 3 ? OpsFindingSeverity.Critical : OpsFindingSeverity.Warning;
        var lagSeconds = lag.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
        var thresholdSeconds = threshold.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture);
        context.Findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleCacheInvalidationLag, subject),
            Rule = RuleCacheInvalidationLag,
            Severity = severity,
            Title = "Catalog cache invalidation lag exceeds threshold",
            Explanation =
                $"Task '{snapshot.RevisionLag.TaskId}' (serving catalog revision {snapshot.RevisionLag.CurrentRevision}) " +
                $"observed {lagSeconds}s of invalidation convergence lag, exceeding the {thresholdSeconds}s threshold. " +
                "Verify configuration-generation polling, database latency, and cross-task cache invalidation.",
            DetectedAt = context.Now,
            Subject = subject,
            EvidenceRefs =
            [
                "metric:honua_cache_invalidation_lag_seconds",
                "metric:honua_cache_catalog_revision",
            ],
        });
    }

    private static void EvaluateCacheInProcessTtlMismatch(CacheEvaluationContext context, OpsCacheObservabilitySnapshot snapshot)
    {
        if (!snapshot.Shared.CdnConfigured)
        {
            return;
        }

        var byClass = new Dictionary<string, CacheTtlMismatchObservation>(StringComparer.Ordinal);
        foreach (var item in snapshot.ConfiguredTtlMismatches)
        {
            byClass[item.CacheClass] = item;
        }

        foreach (var item in snapshot.Shared.RuntimeTtlMismatches)
        {
            byClass[item.CacheClass] = item;
        }

        foreach (var mismatch in byClass.Values.OrderBy(static item => item.CacheClass, StringComparer.Ordinal))
        {
            var subject = new OpsFindingSubject { TargetId = "cache", WorkloadId = mismatch.CacheClass };
            var localSeconds = mismatch.InProcessTtl.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture);
            var cdnSeconds = mismatch.CdnTtl.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture);
            context.Findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleCacheInProcessTtlExceedsCdn, subject),
                Rule = RuleCacheInProcessTtlExceedsCdn,
                Severity = OpsFindingSeverity.Warning,
                Title = $"In-process cache TTL exceeds CDN lifetime for {mismatch.CacheClass}",
                Explanation =
                    $"Configured in-process output-cache TTL for '{mismatch.CacheClass}' ({localSeconds}s) is longer than " +
                    $"the CDN shared lifetime ({cdnSeconds}s). Align OutputCache TTLs at or below SharedCache s-maxage so " +
                    "origin tasks never outlive the edge after a purge.",
                DetectedAt = context.Now,
                Subject = subject,
                EvidenceRefs = ["config:OutputCache", "config:SharedCache"],
            });
        }
    }

    private static void EvaluateCachePurgeStorm(CacheEvaluationContext context, CachePurgeWindowSummary purges)
    {
        if (purges.WildcardPurgesLastHour <= context.Options.CacheWildcardPurgesPerHourThreshold)
        {
            return;
        }

        var stormSubject = new OpsFindingSubject { TargetId = "cdn", WorkloadId = "wildcard-purge" };
        context.Findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleCachePurgeStorm, stormSubject),
            Rule = RuleCachePurgeStorm,
            Severity = OpsFindingSeverity.Warning,
            Title = "CDN wildcard purge storm detected",
            Explanation =
                $"{purges.WildcardPurgesLastHour} full-distribution ('/*') CDN purges ran in the last hour, " +
                $"above the threshold of {context.Options.CacheWildcardPurgesPerHourThreshold}/hr. " +
                "Enable tag-based invalidation (SharedCache:CacheTagHeader) or reduce broad admin invalidations.",
            DetectedAt = context.Now,
            Subject = stormSubject,
            EvidenceRefs = ["metric:honua_shared_cache_purge_requests_total"],
        });
    }

    private static void EvaluateCachePurgeFailures(CacheEvaluationContext context, CachePurgeWindowSummary purges)
    {
        if (purges.FailedPurgesLastHour < context.Options.CacheFailedPurgesThreshold
            && !purges.ReliabilityInFailureHoldOff)
        {
            return;
        }

        var failSubject = new OpsFindingSubject { TargetId = "cdn", WorkloadId = "purge-delivery" };
        var severity = purges.ReliabilityInFailureHoldOff || purges.FailedPurgesLastHour >= 3
            ? OpsFindingSeverity.Critical
            : OpsFindingSeverity.Warning;
        context.Findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleCachePurgeFailed, failSubject),
            Rule = RuleCachePurgeFailed,
            Severity = severity,
            Title = "CDN purge submissions are failing",
            Explanation =
                $"{purges.FailedPurgesLastHour} CDN purge submission(s) failed or timed out in the last hour" +
                (purges.ReliabilityInFailureHoldOff ? " and purge-backed long lifetimes are currently paused." : ".") +
                " Check CDN credentials, throttling quotas, and connectivity, then re-purge affected paths.",
            DetectedAt = context.Now,
            Subject = failSubject,
            EvidenceRefs =
            [
                "metric:honua_shared_cache_purge_requests_total",
                "metric:honua_shared_cache_purge_duration_seconds",
            ],
        });
    }

    private static void EvaluateCacheVariantExplosion(CacheEvaluationContext context, SharedCacheObservabilitySnapshot shared)
    {
        var threshold = context.Options.CacheVariantsPerKeyThreshold;
        foreach (var variant in shared.KeyVariants
                     .Where(item => item.VariantCount > threshold)
                     .OrderByDescending(static item => item.VariantCount)
                     .ThenBy(static item => item.LogicalKey, StringComparer.Ordinal)
                     .Take(10))
        {
            var subject = new OpsFindingSubject { TargetId = variant.CacheClass, WorkloadId = variant.LogicalKey };
            context.Findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleCacheVariantExplosion, subject),
                Rule = RuleCacheVariantExplosion,
                Severity = OpsFindingSeverity.Warning,
                Title = "Cache key variant explosion detected",
                Explanation =
                    $"Logical cache key '{variant.LogicalKey}' ({variant.CacheClass}) accumulated {variant.VariantCount} " +
                    $"distinct variants in the active window, exceeding the threshold of {threshold}. " +
                    "Narrow Vary headers or query-parameter forwarding to reduce cache fragmentation.",
                DetectedAt = context.Now,
                Subject = subject,
                EvidenceRefs = ["metric:honua_shared_cache_key_variants"],
            });
        }
    }

    private static void EvaluateCacheSecurityViolations(CacheEvaluationContext context, SharedCacheObservabilitySnapshot shared)
    {
        foreach (var violation in shared.SecurityViolations
                     .OrderByDescending(static item => item.LastObservedAt)
                     .ThenBy(static item => item.RouteOrPath, StringComparer.Ordinal)
                     .Take(10))
        {
            var subject = new OpsFindingSubject { TargetId = violation.Reason, WorkloadId = violation.RouteOrPath };
            context.Findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleCacheSecurityViolation, subject),
                Rule = RuleCacheSecurityViolation,
                Severity = OpsFindingSeverity.Critical,
                Title = "Cache security guard intercepted unsafe shared-cache behavior",
                Explanation =
                    $"Detected {violation.Count} cache security violation(s) of kind '{violation.Reason}' on '{violation.RouteOrPath}'. " +
                    "The response was forced to private, no-store and stale cached copies were evicted. Inspect endpoint access and cache policy wiring.",
                DetectedAt = context.Now,
                Subject = subject,
                EvidenceRefs = ["metric:honua_shared_cache_security_violations_total"],
            });
        }
    }

    private readonly record struct CacheEvaluationContext(
        DateTimeOffset Now,
        OpsFindingsOptions Options,
        List<OpsFinding> Findings);
}
