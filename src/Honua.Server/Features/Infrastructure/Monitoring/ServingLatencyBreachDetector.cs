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
    {
        var breachSpan = Window(options) * options.ServingLatencyBreachWindowCount;
        var quietSpan = TimeSpan.FromMinutes(options.ServingLatencyQuietRetentionMinutes);
        return (quietSpan > breachSpan ? quietSpan : breachSpan) + BucketWidth;
    }

    internal static IEnumerable<OpsFinding> SustainedBreachFindings(
        IReadOnlyList<OpsHealthLatencyRow> rows,
        OpsFindingsOptions options,
        DateTimeOffset now)
    {
        foreach (var protocol in rows.GroupBy(row => row.Point.Protocol, StringComparer.Ordinal))
        {
            var merged = MergeBucketsNewestFirst(protocol);
            if (EvaluateProtocol(merged, options, now) is { } finding)
            {
                yield return finding;
            }
        }
    }

    internal static IEnumerable<OpsHealthLatencyPoint> SustainedBreaches(
        IReadOnlyList<OpsHealthLatencyRow> rows, OpsFindingsOptions options)
        => rows
            .GroupBy(row => row.Point.Protocol, StringComparer.Ordinal)
            .Select(protocol => RecentBuckets(MergeBucketsNewestFirst(protocol), options))
            .Where(buckets => IsSustained(buckets, options))
            .Select(buckets => buckets[0].Point);

    private static OpsFinding? EvaluateProtocol(
        List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> merged,
        OpsFindingsOptions options,
        DateTimeOffset now)
    {
        var recent = RecentBuckets(merged, options);
        if (IsSustained(recent, options))
        {
            return ToFinding(recent[0].Point, options, now);
        }

        if (merged[0].Point.RequestCount >= options.ServingLatencyMinSampleCount)
        {
            return null;
        }

        var quietRetention = TimeSpan.FromMinutes(options.ServingLatencyQuietRetentionMinutes);
        var lastBreach = FindLastSustainedBreach(merged, options);
        if (lastBreach is null || now - lastBreach.Value.BucketStart >= quietRetention)
        {
            return null;
        }

        var expiresAt = lastBreach.Value.BucketStart + quietRetention;
        return ToQuietFinding(
            merged[0].Point,
            new QuietBreachInfo(lastBreach.Value.BucketStart, expiresAt, now),
            options);
    }

    private readonly record struct QuietBreachInfo(
        DateTimeOffset LastMeasuredAt,
        DateTimeOffset ExpiresAt,
        DateTimeOffset Now);

    private static (DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)? FindLastSustainedBreach(
        List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> merged,
        OpsFindingsOptions options)
    {
        var window = Window(options);
        for (var i = 0; i < merged.Count; i++)
        {
            var oldestAllowed = merged[i].BucketStart - (window * options.ServingLatencyBreachWindowCount);
            var slice = merged.Skip(i).TakeWhile(bucket => bucket.BucketStart > oldestAllowed).ToList();
            if (slice.Count > 0 && IsSustained(slice, options))
            {
                return slice[0];
            }
        }

        return null;
    }

    private static OpsFinding ToQuietFinding(
        OpsHealthLatencyPoint latest,
        QuietBreachInfo quiet,
        OpsFindingsOptions options)
    {
        var subject = new OpsFindingSubject { Protocol = latest.Protocol };
        var explanation = string.Create(
            CultureInfo.InvariantCulture,
            $"Not enough traffic to confirm recovery ({latest.RequestCount} requests in the latest minute; need at least {options.ServingLatencyMinSampleCount}). Last measured breach at {quiet.LastMeasuredAt:O}. This finding ends at {quiet.ExpiresAt:O} if no new measurement arrives.");
        return new OpsFinding
        {
            Id = OpsFindingId.Create(OpsFindingsService.RuleServingLatencySlo, subject),
            Rule = OpsFindingsService.RuleServingLatencySlo,
            Severity = OpsFindingSeverity.Warning,
            Title = $"{latest.Protocol} requests breached targets (traffic is now quiet)",
            Explanation = explanation,
            DetectedAt = quiet.Now,
            Subject = subject,
            EvidenceRefs = ["GET /api/v1/admin/observability/ops-health/history", $"protocol:{latest.Protocol}"],
            RecommendedAction = null,
        };
    }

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
    private static List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> MergeBucketsNewestFirst(
        IGrouping<string, OpsHealthLatencyRow> protocol)
        => protocol
            .GroupBy(row => row.BucketStart)
            .Select(bucket => (BucketStart: bucket.Key, Point: OpsHealthRollupAggregation.MergeAcrossReplicas(
                protocol.Key, bucket.Select(row => row.Point).ToArray())))
            .OrderByDescending(bucket => bucket.BucketStart)
            .ToList();

    private static List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> RecentBuckets(
        List<(DateTimeOffset BucketStart, OpsHealthLatencyPoint Point)> merged, OpsFindingsOptions options)
    {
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
