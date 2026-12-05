// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Each persisted bucket holds the rolling serving window (the lookback) as it stood at that minute, so one slow burst
// shows up in every bucket for a whole window. A protocol breaches only when every bucket (replicas merged) over
// several consecutive windows has enough requests and misses a target, and those buckets reach back at least that
// many windows minus one with no window left unsampled: a cold start or a closing stream cannot fill that span.
internal static class ServingLatencyBreachDetector
{
    private static readonly TimeSpan BucketWidth = TimeSpan.FromMinutes(1);

    internal static TimeSpan ReadWindow(OpsFindingsOptions options)
        => Window(options) * options.ServingLatencyBreachWindowCount + BucketWidth;

    internal static IEnumerable<OpsHealthLatencyPoint> SustainedBreaches(
        IReadOnlyList<OpsHealthLatencyRow> rows, OpsFindingsOptions options)
        => rows
            .GroupBy(row => row.Point.Protocol, StringComparer.Ordinal)
            .Select(protocol => RecentBuckets(protocol, options))
            .Where(buckets => IsSustained(buckets, options))
            .Select(buckets => buckets[0].Point);

    internal static OpsFinding ToFinding(OpsHealthLatencyPoint point, OpsFindingsOptions options, DateTimeOffset now)
    {
        var subject = new OpsFindingSubject { Protocol = point.Protocol };
        return new OpsFinding
        {
            Id = OpsFindingId.Create(OpsFindingsService.RuleServingLatencySlo, subject),
            Rule = OpsFindingsService.RuleServingLatencySlo,
            Severity = OpsFindingSeverity.Warning,
            Title = Title(point, options),
            Explanation = Explanation(point, options),
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = ["GET /api/v1/admin/observability/ops-health/history", $"protocol:{point.Protocol}"],
            RecommendedAction = null,
        };
    }

    private static TimeSpan Window(OpsFindingsOptions options) => TimeSpan.FromMinutes(options.ServingLatencyLookbackMinutes);

    // The buckets of the newest consecutive windows, newest first, with replicas merged per minute.
    private static List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> RecentBuckets(
        IGrouping<string, OpsHealthLatencyRow> protocol, OpsFindingsOptions options)
    {
        var merged = protocol
            .GroupBy(row => row.BucketStart)
            .Select(bucket => (BucketStart: bucket.Key, Point: OpsHealthRollupAggregation.MergeAcrossReplicas(
                protocol.Key, bucket.Select(row => row.Point).ToArray())))
            .OrderByDescending(bucket => bucket.BucketStart)
            .ToList();
        var oldestAllowed = merged[0].BucketStart - (Window(options) * options.ServingLatencyBreachWindowCount);
        return merged.TakeWhile(bucket => bucket.BucketStart > oldestAllowed).ToList();
    }

    private static bool IsSustained(List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> newestFirst, OpsFindingsOptions options)
    {
        var window = Window(options);
        var reach = newestFirst[0].BucketStart - newestFirst[^1].BucketStart;
        return reach >= window * (options.ServingLatencyBreachWindowCount - 1)
            && newestFirst.Zip(newestFirst.Skip(1)).All(pair => pair.First.BucketStart - pair.Second.BucketStart <= window)
            && newestFirst.All(bucket => IsBreach(bucket.Point, options));
    }

    private static bool IsBreach(OpsHealthLatencyPoint point, OpsFindingsOptions options)
        => point.RequestCount >= options.ServingLatencyMinSampleCount
            && (IsSlow(point, options) || IsFailing(point, options));

    private static bool IsSlow(OpsHealthLatencyPoint point, OpsFindingsOptions options)
        => point.P95Ms >= options.ServingLatencyP95ThresholdMs || point.P99Ms >= options.ServingLatencyP99ThresholdMs;

    // The burn rate is the error rate relative to the error budget; a fast burn catches a spike sharper than the raw rate.
    private static bool IsFailing(OpsHealthLatencyPoint point, OpsFindingsOptions options)
        => point.ErrorRate >= options.ServingErrorRateThreshold
            || point.ErrorRate / options.ServingErrorRateThreshold >= options.ServingErrorBudgetBurnRateThreshold;

    private static string Title(OpsHealthLatencyPoint point, OpsFindingsOptions options)
        => (IsSlow(point, options), IsFailing(point, options)) switch
        {
            (true, true) => $"{point.Protocol} requests are slow and failing",
            (true, false) => $"{point.Protocol} requests are slow",
            _ => $"{point.Protocol} requests are failing",
        };

    private static string Explanation(OpsHealthLatencyPoint point, OpsFindingsOptions options)
    {
        var latency = string.Create(CultureInfo.InvariantCulture,
            $"Over the last {options.ServingLatencyBreachWindowCount * options.ServingLatencyLookbackMinutes:0} minutes, 99% of {point.Protocol} requests took up to {Seconds(point.P99Ms)} (target under {Seconds(options.ServingLatencyP99ThresholdMs)})");
        var tail = string.Create(CultureInfo.InvariantCulture,
            $"and 95% took up to {Seconds(point.P95Ms)} (target under {Seconds(options.ServingLatencyP95ThresholdMs)}); {point.ErrorRate:P1} failed (target under {options.ServingErrorRateThreshold:P0}).");
        var volume = string.Create(CultureInfo.InvariantCulture, $"The latest minute had {point.RequestCount} requests.");
        return $"{latency} {tail} {volume} No automatic action is offered: a protocol-wide slowdown has no single safe fix.";
    }

    private static string Seconds(double milliseconds)
        => string.Create(CultureInfo.InvariantCulture, $"{milliseconds / 1000:0.#} s");
}
