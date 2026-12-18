// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.SharedCaching;

internal readonly record struct CacheClassHitRatioObservation
{
    public required string CacheClass { get; init; }

    public required long Hits { get; init; }

    public required long Misses { get; init; }

    public required long Bypasses { get; init; }

    internal long Lookups => Hits + Misses;

    internal double HitRatio => Lookups > 0 ? (double)Hits / Lookups : 0d;
}

internal readonly record struct CacheKeyVariantObservation(
    string CacheClass,
    string LogicalKey,
    int VariantCount);

internal readonly record struct CacheTtlMismatchObservation
{
    public required string CacheClass { get; init; }

    public required TimeSpan InProcessTtl { get; init; }

    public required TimeSpan CdnTtl { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }
}

internal readonly record struct CacheSecurityViolationObservation
{
    public required string Reason { get; init; }

    public required string RouteOrPath { get; init; }

    public required int Count { get; init; }

    public required DateTimeOffset LastObservedAt { get; init; }
}

internal readonly record struct CachePurgeWindowSummary
{
    public required int WildcardPurgesLastHour { get; init; }

    public required int FailedPurgesLastHour { get; init; }

    public required int TotalPurgesLastHour { get; init; }

    public required bool ReliabilityInFailureHoldOff { get; init; }
}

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

internal readonly record struct SharedCacheRuntimeContext
{
    public bool CdnConfigured { get; init; }

    public bool ReliabilityInFailureHoldOff { get; init; }
}
