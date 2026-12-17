// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.SharedCaching;

internal readonly record struct CacheClassHitRatioObservation(
    string CacheClass,
    long Hits,
    long Misses,
    long Bypasses)
{
    internal long Lookups => Hits + Misses;

    internal double HitRatio => Lookups > 0 ? (double)Hits / Lookups : 0d;
}

internal readonly record struct CacheKeyVariantObservation(
    string CacheClass,
    string LogicalKey,
    int VariantCount);

internal readonly record struct CacheTtlMismatchObservation(
    string CacheClass,
    TimeSpan InProcessTtl,
    TimeSpan CdnTtl,
    DateTimeOffset ObservedAt);

internal readonly record struct CacheSecurityViolationObservation(
    string Reason,
    string RouteOrPath,
    int Count,
    DateTimeOffset LastObservedAt);

internal readonly record struct CachePurgeWindowSummary(
    int WildcardPurgesLastHour,
    int FailedPurgesLastHour,
    int TotalPurgesLastHour,
    bool ReliabilityInFailureHoldOff);

internal sealed record SharedCacheObservabilitySnapshot
{
    public required DateTimeOffset CapturedAt { get; init; }

    public required IReadOnlyList<CacheClassHitRatioObservation> RouteClasses { get; init; }

    public required IReadOnlyList<CacheKeyVariantObservation> KeyVariants { get; init; }

    public required IReadOnlyList<CacheTtlMismatchObservation> RuntimeTtlMismatches { get; init; }

    public required IReadOnlyList<CacheSecurityViolationObservation> SecurityViolations { get; init; }

    public required CachePurgeWindowSummary Purges { get; init; }

    public required bool CdnConfigured { get; init; }
}

internal readonly record struct CacheVariantSample(
    string CacheClass,
    string LogicalKey,
    ulong VariantHash);

internal readonly record struct CachePurgeEvent(
    string Scope,
    string Outcome,
    string Reason);

internal readonly record struct CacheSecurityViolationInput(
    string Reason,
    string RouteOrPath);

internal readonly record struct SharedCacheRuntimeContext(
    bool CdnConfigured,
    bool ReliabilityInFailureHoldOff);
