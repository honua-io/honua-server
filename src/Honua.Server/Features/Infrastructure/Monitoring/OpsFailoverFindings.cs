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
            .Select(database => LatestFailover([.. database.OrderByDescending(static report => report.At)], reports))];

    internal static OpsFinding ToFinding(OpsPlatformReport[] failover, DateTimeOffset now)
    {
        var latest = failover[^1].Finding;
        var reasons = string.Join("; ", failover.Select(static report => report.Reason.TrimEnd('.'))
            .Where(static reason => reason.Length > 0).Distinct(StringComparer.Ordinal));
        return OpsExternalEventMapper.AgeOneTimeEvent(latest, now) with
        {
            Id = OpsFindingId.Create(Rule, latest.Subject.TargetId ?? "unknown"),
            Rule = Rule,
            Title = "The database failed over to its standby",
            Explanation = (reasons.Length == 0 ? "" : $"AWS reported: {reasons}. ")
                + "Requests that need the database fail for a minute or two and can then be sent again. The server reconnects by itself; no action is needed unless requests still fail.",
            DetectedAt = failover[0].At,
            EvidenceRefs = [.. failover.SelectMany(static report => report.Finding.EvidenceRefs).Distinct(StringComparer.Ordinal)],
        };
    }

    private static OpsPlatformReport[] LatestFailover(OpsPlatformReport[] newestFirst, IReadOnlyList<OpsPlatformReport> reports)
    {
        var length = 1;
        while (length < newestFirst.Length && newestFirst[length - 1].At - newestFirst[length].At <= SameFailover)
        {
            length++;
        }

        var (ended, started) = (newestFirst[0], newestFirst[length - 1]);
        var restarts = reports.Where(report => report.Rule == RestartRule
            && report.Finding.Subject.TargetId == ended.Finding.Subject.TargetId
            && report.At >= started.At - RestartOfTheFailover
            && report.At <= ended.At + RestartOfTheFailover);
        return [.. newestFirst.Take(length).Concat(restarts).OrderBy(static report => report.At)];
    }
}
