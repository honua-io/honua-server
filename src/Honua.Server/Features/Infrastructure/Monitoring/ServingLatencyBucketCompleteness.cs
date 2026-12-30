// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Multi-replica servers flush one-minute latency buckets on independent timers. Holding back
// a recent incomplete bucket prevents a healthy replica from briefly masking a breaching peer;
// once the grace expires, evaluation proceeds so a stopped server cannot stall findings.
internal static class ServingLatencyBucketCompleteness
{
    // Slightly above two default flush intervals; caps how long a stopped server delays a bucket.
    internal static readonly TimeSpan IncompleteBucketGrace = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ActiveReplicaWindow = TimeSpan.FromMinutes(5);

    internal static IReadOnlyList<OpsHealthLatencyRow> ExcludeIncompleteRecentBuckets(
        IReadOnlyList<OpsHealthLatencyRow> rows,
        DateTimeOffset now)
    {
        if (rows.Count <= 1)
        {
            return rows;
        }

        List<OpsHealthLatencyRow>? filtered = null;
        foreach (var protocolRows in rows.GroupBy(row => row.Point.Protocol, StringComparer.Ordinal))
        {
            var list = protocolRows.ToList();
            var kept = FilterProtocolRows(list, now);
            if (filtered is not null)
            {
                filtered.AddRange(kept);
            }
            else if (kept.Count != list.Count)
            {
                filtered = [];
                foreach (var previous in rows.GroupBy(row => row.Point.Protocol, StringComparer.Ordinal))
                {
                    if (string.Equals(previous.Key, protocolRows.Key, StringComparison.Ordinal))
                    {
                        break;
                    }

                    filtered.AddRange(previous);
                }

                filtered.AddRange(kept);
            }
        }

        return filtered ?? rows;
    }

    private static List<OpsHealthLatencyRow> FilterProtocolRows(
        List<OpsHealthLatencyRow> protocolRows,
        DateTimeOffset now)
    {
        var latestBucket = protocolRows.Max(row => row.BucketStart);
        var activeCutoff = latestBucket - ActiveReplicaWindow;
        var expectedReplicaCount = protocolRows
            .Where(row => row.BucketStart >= activeCutoff)
            .Select(row => row.ReplicaId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (expectedReplicaCount <= 1)
        {
            return protocolRows;
        }

        var incompleteRecent = protocolRows
            .GroupBy(row => row.BucketStart)
            .Where(bucket => now - bucket.Key < IncompleteBucketGrace
                && bucket.Select(row => row.ReplicaId).Distinct(StringComparer.Ordinal).Count() < expectedReplicaCount)
            .Select(bucket => bucket.Key)
            .ToHashSet();
        return incompleteRecent.Count == 0
            ? protocolRows
            : protocolRows.Where(row => !incompleteRecent.Contains(row.BucketStart)).ToList();
    }
}
