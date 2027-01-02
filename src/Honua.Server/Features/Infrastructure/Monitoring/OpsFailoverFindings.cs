// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// A failover is reported when it starts, when the instance restarts and when it ends. All of them are one finding.
internal static class OpsFailoverFindings
{
    internal const string Rule = "rds-failover";
    internal const string RestartRule = "rds-availability";

    private static readonly TimeSpan SameFailover = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RestartOfTheFailover = TimeSpan.FromMinutes(10);

    internal static IReadOnlyList<OpsPlatformReport[]> Follow(IReadOnlyList<OpsPlatformReport> reports)
        => [.. reports.Where(static report => report.Rule == Rule)
            .GroupBy(static report => report.Finding.Subject.TargetId, StringComparer.Ordinal)
            .SelectMany(database => EachFailover([.. database.OrderBy(static report => report.At)], reports))];

    internal static OpsFinding ToFinding(OpsPlatformReport[] failover, DateTimeOffset now)
    {
        var latest = failover[^1].Finding;
        var reasons = string.Join("; ", failover.Select(static report => report.Reason.TrimEnd('.'))
            .Where(static reason => reason.Length > 0).Distinct(StringComparer.Ordinal));
        return OpsExternalEventMapper.AgeOneTimeEvent(latest, now) with
        {
            Id = OpsFindingId.Create(Rule, $"{latest.Subject.TargetId}|{FirstReport(failover).Finding.EvidenceRefs[0]}"),
            Rule = Rule,
            Title = "The database failed over to its standby",
            Explanation = (reasons.Length == 0 ? "" : $"AWS reported: {reasons}. ")
                + "Requests that need the database fail for a minute or two and can then be sent again. The server reconnects by itself; no action is needed unless requests still fail.",
            DetectedAt = failover[0].At,
            EvidenceRefs = [.. failover.SelectMany(static report => report.Finding.EvidenceRefs).Distinct(StringComparer.Ordinal)],
        };
    }

    private static OpsPlatformReport FirstReport(OpsPlatformReport[] failover) => failover.First(static report => report.Rule == Rule);

    private static IEnumerable<OpsPlatformReport[]> EachFailover(OpsPlatformReport[] oldestFirst, IReadOnlyList<OpsPlatformReport> reports)
    {
        var first = 0;
        for (var next = 1; next <= oldestFirst.Length; next++)
        {
            if (next == oldestFirst.Length || oldestFirst[next].At - oldestFirst[next - 1].At > SameFailover)
            {
                yield return WithItsRestarts(oldestFirst[first..next], reports);
                first = next;
            }
        }
    }

    private static OpsPlatformReport[] WithItsRestarts(OpsPlatformReport[] failover, IReadOnlyList<OpsPlatformReport> reports)
    {
        var (started, ended) = (failover[0], failover[^1]);
        var restarts = reports.Where(report => report.Rule == RestartRule
            && report.Finding.Subject.TargetId == ended.Finding.Subject.TargetId
            && report.At >= started.At - RestartOfTheFailover
            && report.At <= ended.At + RestartOfTheFailover);
        return [.. failover.Concat(restarts).OrderBy(static report => report.At)];
    }
}
