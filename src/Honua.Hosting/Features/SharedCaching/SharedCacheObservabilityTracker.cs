// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.SharedCaching;

// Bounded, lock-protected in-process cache telemetry store feeding OTel metrics and OpsFindings cache detectors.
internal sealed partial class SharedCacheObservabilityTracker(TimeProvider? timeProvider = null)
{
    internal const int MaxTrackedLogicalKeys = 512;
    internal const int MaxVariantsPerLogicalKey = 256;
    internal const int MaxPurgeEvents = 512;
    internal const int MaxSecurityViolations = 64;

    private static readonly TimeSpan OutcomeWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan VariantWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PurgeWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan SecurityWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan TtlMismatchWindow = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();

    private readonly Dictionary<string, OutcomeRing> _outcomesByClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VariantBucket> _variantsByKey = new(StringComparer.Ordinal);
    private readonly Queue<TimestampedPurge> _purges = new(MaxPurgeEvents);
    private readonly Dictionary<string, CacheTtlMismatchObservation> _ttlMismatches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SecurityViolationBucket> _securityViolations = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastAccessChangeAt;

    internal DateTimeOffset? LastAccessChangeAt
    {
        get { lock (_gate) { return _lastAccessChangeAt; } }
    }

    internal void RecordOutcome(string cacheClass, string outcome)
    {
        var normalizedClass = string.IsNullOrWhiteSpace(cacheClass) ? "unclassified" : cacheClass;
        var minuteEpoch = _clock.GetUtcNow().ToUnixTimeSeconds() / 60;
        lock (_gate)
        {
            if (!_outcomesByClass.TryGetValue(normalizedClass, out var ring))
            {
                ring = new OutcomeRing();
                _outcomesByClass[normalizedClass] = ring;
            }

            ring.Add(minuteEpoch, outcome);
        }
    }

    internal int RecordVariant(CacheVariantSample sample)
    {
        if (string.IsNullOrWhiteSpace(sample.LogicalKey))
        {
            return 0;
        }

        var now = _clock.GetUtcNow();
        var cacheClass = string.IsNullOrWhiteSpace(sample.CacheClass) ? "unclassified" : sample.CacheClass;
        var compositeKey = string.Concat(cacheClass, "|", sample.LogicalKey);
        int count;
        var isNew = false;

        lock (_gate)
        {
            PruneVariantsIfAtCapacityLocked(now);
            if (!_variantsByKey.TryGetValue(compositeKey, out var bucket) || now - bucket.WindowStartedAt >= VariantWindow)
            {
                bucket = new VariantBucket(cacheClass, sample.LogicalKey, now);
                _variantsByKey[compositeKey] = bucket;
            }

            bucket.LastSeenAt = now;
            if (bucket.Variants.Count < MaxVariantsPerLogicalKey)
            {
                isNew = bucket.Variants.Add(sample.VariantHash);
            }

            count = bucket.Variants.Count;
        }

        if (isNew)
        {
            SharedCacheMetrics.RecordKeyVariants(cacheClass, count);
        }

        return count;
    }

    internal void RecordPurge(CachePurgeEvent purge)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            PrunePurgesLocked(now);
            if (_purges.Count >= MaxPurgeEvents)
            {
                _purges.Dequeue();
            }

            _purges.Enqueue(new TimestampedPurge(now, purge.Scope, purge.Outcome));
        }
    }

    internal void RecordTtlMismatch(string cacheClass, TimeSpan inProcessTtl, TimeSpan cdnTtl)
    {
        if (inProcessTtl <= cdnTtl)
        {
            return;
        }

        var normalizedClass = string.IsNullOrWhiteSpace(cacheClass) ? "unclassified" : cacheClass;
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            _ttlMismatches[normalizedClass] = new CacheTtlMismatchObservation
            {
                CacheClass = normalizedClass,
                InProcessTtl = inProcessTtl,
                CdnTtl = cdnTtl,
                ObservedAt = now,
            };
        }
    }

    internal void RecordAccessChange(DateTimeOffset? changedAt = null)
    {
        var timestamp = changedAt ?? _clock.GetUtcNow();
        lock (_gate)
        {
            if (_lastAccessChangeAt is null || timestamp > _lastAccessChangeAt.Value)
            {
                _lastAccessChangeAt = timestamp;
            }
        }
    }

    internal void RecordSecurityViolation(CacheSecurityViolationInput violation)
    {
        var now = _clock.GetUtcNow();
        var reason = string.IsNullOrWhiteSpace(violation.Reason) ? "unknown" : violation.Reason;
        var route = NormalizeLogicalKey(violation.RouteOrPath);
        var key = string.Concat(reason, "|", route);

        lock (_gate)
        {
            if (!_securityViolations.TryGetValue(key, out var bucket))
            {
                if (_securityViolations.Count >= MaxSecurityViolations)
                {
                    EvictOldestSecurityViolationLocked();
                }

                bucket = new SecurityViolationBucket(reason, route);
                _securityViolations[key] = bucket;
            }

            bucket.Count++;
            bucket.LastObservedAt = now;
        }

        SharedCacheMetrics.RecordSecurityViolation(reason);
    }

    internal SharedCacheObservabilitySnapshot GetSnapshot(SharedCacheRuntimeContext runtime)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            return new SharedCacheObservabilitySnapshot
            {
                CapturedAt = now,
                RouteClasses = CollectRouteClassesLocked(now),
                KeyVariants = CollectVariantsLocked(now),
                RuntimeTtlMismatches = CollectTtlMismatchesLocked(now),
                SecurityViolations = CollectSecurityViolationsLocked(now),
                Purges = CollectPurgesLocked(now, runtime),
                CdnConfigured = runtime.CdnConfigured,
            };
        }
    }

    private List<CacheClassHitRatioObservation> CollectRouteClassesLocked(DateTimeOffset now)
    {
        var minMinute = (now - OutcomeWindow).ToUnixTimeSeconds() / 60;
        var result = new List<CacheClassHitRatioObservation>(_outcomesByClass.Count);
        foreach (var (cacheClass, ring) in _outcomesByClass)
        {
            var (hits, misses, bypasses) = ring.SumSince(minMinute);
            if (hits + misses + bypasses > 0)
            {
                result.Add(new CacheClassHitRatioObservation
                {
                    CacheClass = cacheClass,
                    Hits = hits,
                    Misses = misses,
                    Bypasses = bypasses,
                });
            }
        }

        return result;
    }

    private List<CacheKeyVariantObservation> CollectVariantsLocked(DateTimeOffset now)
    {
        var cutoff = now - VariantWindow;
        var result = new List<CacheKeyVariantObservation>();
        foreach (var bucket in _variantsByKey.Values)
        {
            if (bucket.LastSeenAt >= cutoff && bucket.Variants.Count > 0)
            {
                result.Add(new CacheKeyVariantObservation(bucket.CacheClass, bucket.LogicalKey, bucket.Variants.Count));
            }
        }

        return result;
    }

    private List<CacheTtlMismatchObservation> CollectTtlMismatchesLocked(DateTimeOffset now)
    {
        var cutoff = now - TtlMismatchWindow;
        var result = new List<CacheTtlMismatchObservation>();
        foreach (var item in _ttlMismatches.Values)
        {
            if (item.ObservedAt >= cutoff)
            {
                result.Add(item);
            }
        }

        return result;
    }

    private List<CacheSecurityViolationObservation> CollectSecurityViolationsLocked(DateTimeOffset now)
    {
        var cutoff = now - SecurityWindow;
        var result = new List<CacheSecurityViolationObservation>();
        foreach (var bucket in _securityViolations.Values)
        {
            if (bucket.LastObservedAt >= cutoff)
            {
                result.Add(new CacheSecurityViolationObservation
                {
                    Reason = bucket.Reason,
                    RouteOrPath = bucket.RouteOrPath,
                    Count = bucket.Count,
                    LastObservedAt = bucket.LastObservedAt,
                });
            }
        }

        return result;
    }

    private CachePurgeWindowSummary CollectPurgesLocked(DateTimeOffset now, SharedCacheRuntimeContext runtime)
    {
        PrunePurgesLocked(now);
        var wildcards = 0;
        var failed = 0;
        foreach (var item in _purges)
        {
            if (string.Equals(item.Scope, "all", StringComparison.Ordinal))
            {
                wildcards++;
            }

            if (item.Outcome is "failed" or "busy" or "canceled")
            {
                failed++;
            }
        }

        return new CachePurgeWindowSummary
        {
            WildcardPurgesLastHour = wildcards,
            FailedPurgesLastHour = failed,
            TotalPurgesLastHour = _purges.Count,
            ReliabilityInFailureHoldOff = runtime.ReliabilityInFailureHoldOff,
        };
    }

    private void PrunePurgesLocked(DateTimeOffset now)
    {
        var cutoff = now - PurgeWindow;
        while (_purges.Count > 0 && _purges.Peek().Timestamp < cutoff)
        {
            _purges.Dequeue();
        }
    }

    private void PruneVariantsIfAtCapacityLocked(DateTimeOffset now)
    {
        if (_variantsByKey.Count < MaxTrackedLogicalKeys)
        {
            return;
        }

        var cutoff = now - VariantWindow;
        string? oldestKey = null;
        var oldestAt = DateTimeOffset.MaxValue;
        var expired = new List<string>();
        foreach (var (key, bucket) in _variantsByKey)
        {
            if (bucket.LastSeenAt < cutoff)
            {
                expired.Add(key);
            }
            else if (bucket.LastSeenAt < oldestAt)
            {
                oldestAt = bucket.LastSeenAt;
                oldestKey = key;
            }
        }

        foreach (var key in expired)
        {
            _variantsByKey.Remove(key);
        }

        if (_variantsByKey.Count >= MaxTrackedLogicalKeys && oldestKey is not null)
        {
            _variantsByKey.Remove(oldestKey);
        }
    }

    private void EvictOldestSecurityViolationLocked()
    {
        string? oldestKey = null;
        var oldestAt = DateTimeOffset.MaxValue;
        foreach (var (key, bucket) in _securityViolations)
        {
            if (bucket.LastObservedAt < oldestAt)
            {
                oldestAt = bucket.LastObservedAt;
                oldestKey = key;
            }
        }

        if (oldestKey is not null)
        {
            _securityViolations.Remove(oldestKey);
        }
    }
}
