// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.SharedCaching;

internal sealed partial class SharedCacheObservabilityTracker
{
    internal static CacheVariantSample BuildVariantSample(HttpContext context, OutputCacheContext? outputCache)
    {
        var cacheClass = SharedCacheMetrics.ResolveCacheClass(context);
        var logicalKey = ResolveLogicalKey(context);
        var hash = ComputeVariantHash(context, outputCache);
        return new CacheVariantSample(cacheClass, logicalKey, hash);
    }

    internal static string ResolveLogicalKey(HttpContext context)
    {
        var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var raw = !string.IsNullOrWhiteSpace(pattern) ? pattern : context.Request.Path.Value ?? "/";
        return NormalizeLogicalKey(raw);
    }

    private static string NormalizeLogicalKey(string raw)
    {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? "/" : raw.Trim();
        return trimmed.Length <= 160 ? trimmed : trimmed[..160];
    }

    private static ulong ComputeVariantHash(HttpContext context, OutputCacheContext? outputCache)
    {
        var hash = 14695981039346656037UL;
        hash = Mix(hash, context.Request.QueryString.Value);
        hash = Mix(hash, context.Request.Headers[HeaderNames.Accept].ToString());
        hash = Mix(hash, context.Request.Headers[HeaderNames.AcceptEncoding].ToString());
        hash = Mix(hash, context.Request.Headers[HeaderNames.AcceptLanguage].ToString());
        hash = Mix(hash, context.Request.Headers[HeaderNames.Origin].ToString());
        hash = Mix(hash, context.Request.Headers["Prefer"].ToString());

        if (outputCache?.CacheVaryByRules.VaryByValues is { Count: > 0 } varyValues)
        {
            foreach (var pair in varyValues.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                hash = Mix(hash, pair.Key);
                hash = Mix(hash, pair.Value);
            }
        }

        return hash;
    }

    private static ulong Mix(ulong hash, string? value)
    {
        const ulong prime = 1099511628211UL;
        hash ^= 0xFFUL;
        hash *= prime;
        if (string.IsNullOrEmpty(value))
        {
            return hash;
        }

        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash;
    }

    private sealed class OutcomeRing
    {
        private const int SlotCount = 16;
        private readonly OutcomeSlot[] _slots = new OutcomeSlot[SlotCount];

        internal void Add(long minuteEpoch, string outcome)
        {
            var index = (int)(Math.Abs(minuteEpoch) % SlotCount);
            ref var slot = ref _slots[index];
            if (slot.MinuteEpoch != minuteEpoch)
            {
                slot = new OutcomeSlot { MinuteEpoch = minuteEpoch };
            }

            switch (outcome)
            {
                case "hit":
                    slot.Hits++;
                    break;
                case "miss":
                    slot.Misses++;
                    break;
                default:
                    slot.Bypasses++;
                    break;
            }
        }

        internal (long Hits, long Misses, long Bypasses) SumSince(long minMinuteEpoch)
        {
            long hits = 0, misses = 0, bypasses = 0;
            for (var i = 0; i < SlotCount; i++)
            {
                if (_slots[i].MinuteEpoch >= minMinuteEpoch)
                {
                    hits += _slots[i].Hits;
                    misses += _slots[i].Misses;
                    bypasses += _slots[i].Bypasses;
                }
            }

            return (hits, misses, bypasses);
        }
    }

    private struct OutcomeSlot
    {
        public long MinuteEpoch;
        public long Hits;
        public long Misses;
        public long Bypasses;
    }

    private sealed class VariantBucket(string cacheClass, string logicalKey, DateTimeOffset startedAt)
    {
        public string CacheClass { get; } = cacheClass;
        public string LogicalKey { get; } = logicalKey;
        public DateTimeOffset WindowStartedAt { get; } = startedAt;
        public DateTimeOffset LastSeenAt { get; set; } = startedAt;
        public HashSet<ulong> Variants { get; } = [];
    }

    private sealed class SecurityViolationBucket(string reason, string routeOrPath)
    {
        public string Reason { get; } = reason;
        public string RouteOrPath { get; } = routeOrPath;
        public int Count { get; set; }
        public DateTimeOffset LastObservedAt { get; set; }
    }

    private readonly record struct TimestampedPurge(DateTimeOffset Timestamp, string Scope, string Outcome);
}
