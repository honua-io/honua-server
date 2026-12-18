// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Honua.Infrastructure.SharedCaching;

// Reuse the exported Honua meter and bounded dimensions; resource identifiers belong in purge records.
internal static class SharedCacheMetrics
{
    private static readonly Meter Meter = new("Honua");
    private static readonly Counter<long> OutputRequests = Meter.CreateCounter<long>(
        "honua_shared_cache_output_requests_total", description: "Origin output-cache outcomes by response class.");
    private static readonly Histogram<double> EntryAge = Meter.CreateHistogram<double>(
        "honua_shared_cache_entry_age_seconds", unit: "s", description: "Age of cached responses when served from origin output cache, by response class.");
    private static readonly Histogram<long> KeyVariants = Meter.CreateHistogram<long>(
        "honua_shared_cache_key_variants", description: "Distinct observed cache-key variants per logical resource key, by response class.");
    private static readonly Counter<long> SecurityViolations = Meter.CreateCounter<long>(
        "honua_shared_cache_security_violations_total", description: "Detected cache security guard violations by reason.");
    private static readonly Counter<long> PurgeRequests = Meter.CreateCounter<long>(
        "honua_shared_cache_purge_requests_total", description: "Logical CDN submissions after retries, by reason, scope and outcome.");
    private static readonly Histogram<double> PurgeDuration = Meter.CreateHistogram<double>(
        "honua_shared_cache_purge_duration_seconds", unit: "s", description: "CDN submission duration including bounded retries.");
    private static readonly Counter<long> WarmRequests = Meter.CreateCounter<long>(
        "honua_shared_cache_warm_requests_total", description: "Post-purge hot-tile warming attempts by trigger and outcome.");
    private static readonly Histogram<double> WarmDuration = Meter.CreateHistogram<double>(
        "honua_shared_cache_warm_duration_seconds", unit: "s", description: "Duration of hot-tile warming runs by trigger.");

    internal static void RecordOutput(HttpContext context, string outcome)
        => OutputRequests.Add(1,
            new KeyValuePair<string, object?>("cache_class", ResolveCacheClass(context)),
            new KeyValuePair<string, object?>("outcome", outcome));

    internal static void RecordEntryAge(HttpContext context, TimeSpan age)
        => EntryAge.Record(
            Math.Max(0d, age.TotalSeconds),
            new KeyValuePair<string, object?>("cache_class", ResolveCacheClass(context)));

    internal static void RecordKeyVariants(string cacheClass, int variantCount)
        => KeyVariants.Record(
            Math.Max(1, variantCount),
            new KeyValuePair<string, object?>("cache_class", string.IsNullOrWhiteSpace(cacheClass) ? "unclassified" : cacheClass));

    internal static void RecordSecurityViolation(string reason)
        => SecurityViolations.Add(1,
            new KeyValuePair<string, object?>("reason", string.IsNullOrWhiteSpace(reason) ? "unknown" : reason));

    internal static void RecordPurge(CdnPurgeCause cause, CdnPurgeSample sample)
    {
        var reason = cause.Reason is "admin" or "edit" or "release" or "operation" ? cause.Reason : "other";
        var scope = ResolvePurgeScope(sample.Paths);
        TagList tags = new() { { "reason", reason }, { "scope", scope }, { "outcome", sample.Outcome } };
        PurgeRequests.Add(1, tags);
        PurgeDuration.Record(sample.Duration.TotalSeconds, tags);
    }

    internal static void RecordWarmAttempt(string trigger, string outcome)
        => WarmRequests.Add(1,
            new KeyValuePair<string, object?>("trigger", trigger),
            new KeyValuePair<string, object?>("outcome", outcome));

    internal static void RecordWarmDuration(string trigger, TimeSpan duration)
        => WarmDuration.Record(
            Math.Max(0d, duration.TotalSeconds),
            new KeyValuePair<string, object?>("trigger", trigger));

    internal static string ResolveCacheClass(HttpContext context)
        => SharedCacheResponse.DeclaredClass(context)?.ToString() ?? "unclassified";

    internal static string ResolvePurgeScope(IReadOnlyCollection<string> paths)
        => paths.Contains("/*") ? "all"
            : paths.All(CdnCacheTags.IsTagInvalidation) ? "tags" : "paths";
}

internal readonly record struct CdnPurgeSample(IReadOnlyCollection<string> Paths, string Outcome, TimeSpan Duration);
