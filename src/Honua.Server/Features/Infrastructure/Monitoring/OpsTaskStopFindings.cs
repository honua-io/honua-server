// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Reads stopped server tasks and keeps one finding per service and kind of stop, however many tasks stopped.
internal static class OpsTaskStopFindings
{
    internal const string CrashLoopRule = "ecs-task-crash-loop";
    private const string ErrorExitRule = "ecs-task-stopped";
    private const string OutOfMemoryRule = "ecs-task-oom";
    private const string StartFailedRule = "ecs-task-start-failed";
    internal const string ImagePullRule = "image-pull-failed";
    internal const string FailedHealthChecksRule = "ecs-task-unhealthy";

    private const int CrashLoopTasks = 3;
    private const int RepeatedReplacements = 2;
    private static readonly TimeSpan CrashLoopWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CountedWindow = OpsExternalEventMapper.OneTimeEventActionableFor;

    internal static bool Covers(string rule)
        => rule is ErrorExitRule or OutOfMemoryRule or StartFailedRule or FailedHealthChecksRule;

    internal static bool StoppedWhileRunning(string rule) => rule is ErrorExitRule or OutOfMemoryRule;

    internal static OpsExternalEventTemplate? Template(JsonElement detail)
    {
        var stoppedReason = Text(detail, "stoppedReason");
        var failedHealthChecks = IsFailedHealthCheck(stoppedReason);
        if (Text(detail, "lastStatus") != "STOPPED" || (!failedHealthChecks && IsPlannedStop(Text(detail, "stopCode"))))
        {
            return null;
        }

        var containers = OpsPlatformEventReason.Containers(detail);
        bool Mentions(string cause) => stoppedReason.Contains(cause, StringComparison.OrdinalIgnoreCase)
            || containers.Any(container => Text(container, "reason").Contains(cause, StringComparison.OrdinalIgnoreCase));

        if (Mentions("CannotPullContainerError"))
        {
            return new(ImagePullRule, "A server image could not be pulled", "Check the image digest, registry access and task execution-role permissions. Changing task capacity will not repair registry credentials.");
        }

        if (Mentions("OutOfMemory"))
        {
            return new(OutOfMemoryRule, "A server task ran out of memory", "Check task memory and workload pressure. A memory increase changes cost and requires operator approval.");
        }

        if (failedHealthChecks)
        {
            return new(FailedHealthChecksRule, "Server tasks keep failing their health checks", "The server stopped answering and was replaced. Check the replaced tasks' logs and memory for what blocked them.");
        }

        if (Text(detail, "stopCode") == "TaskFailedToStart" || Mentions("ResourceInitializationError"))
        {
            return new(StartFailedRule, "A server task could not start", "Check that the task can reach the secrets, keys, log group and network it names.");
        }

        return containers.Any(container => OpsPlatformEventReason.ExitCode(container) is { } code && code != 0)
            ? new(ErrorExitRule, "A server task stopped with an error", "Check the active deployment and the task's log. Repeated failures may indicate a crash loop.")
            : null;
    }

    // A replacement for a lost task leaves a gap; a task of a deployment that has not completed runs beside the old ones.
    internal static OpsFinding DescribeCapacity(OpsPlatformReport report, OpsReleaseFindings releases)
        => report.Rule != StartFailedRule ? report.Finding : report.Finding with
        {
            Explanation = report.Finding.Explanation + (releases.HadCompleted(report.DeploymentId)
                ? " The service runs with fewer tasks until one starts."
                : " If the task belongs to a new release, the previous tasks may still be serving."),
        };

    internal static IEnumerable<OpsFinding> Open(IEnumerable<OpsFinding> mapped, DateTimeOffset now)
        => mapped.Where(finding => Covers(finding.Rule))
            .GroupBy(finding => finding.Subject.TargetId, StringComparer.Ordinal)
            .SelectMany(service => OpenForService([.. service.OrderByDescending(finding => finding.DetectedAt)], now));

    private static IEnumerable<OpsFinding> OpenForService(OpsFinding[] newestFirst, DateTimeOffset now)
    {
        var crashLoop = CrashLoop(newestFirst.Where(finding => finding.Rule != FailedHealthChecksRule), now);
        if (crashLoop is not null)
        {
            yield return crashLoop;
        }

        foreach (var stops in newestFirst.GroupBy(finding => finding.Rule, StringComparer.Ordinal))
        {
            if ((crashLoop is null || stops.Key == FailedHealthChecksRule) && Summarize([.. stops], now) is { } summary)
            {
                yield return summary;
            }
        }
    }

    private static OpsFinding? CrashLoop(IEnumerable<OpsFinding> newestFirst, DateTimeOffset now)
    {
        var crashes = newestFirst
            .Where(finding => finding.DetectedAt >= now - CrashLoopWindow && !string.IsNullOrWhiteSpace(finding.Subject.OperationId))
            .DistinctBy(finding => finding.Subject.OperationId)
            .ToArray();
        if (crashes.Length < CrashLoopTasks)
        {
            return null;
        }

        var latest = crashes[0];
        return new OpsFinding
        {
            Id = OpsFindingId.Create(CrashLoopRule, latest.Subject.TargetId ?? "unknown"),
            Rule = CrashLoopRule,
            Severity = OpsFindingSeverity.Critical,
            Title = "Server tasks are repeatedly stopping",
            Explanation = $"{crashes.Length} tasks stopped with errors in 15 minutes. The latest: {latest.Title}. {latest.Explanation}",
            DetectedAt = latest.DetectedAt,
            Subject = new OpsFindingSubject { TargetId = latest.Subject.TargetId },
            EvidenceRefs = [.. crashes.SelectMany(finding => finding.EvidenceRefs)],
        };
    }

    private static OpsFinding? Summarize(OpsFinding[] newestFirst, DateTimeOffset now)
    {
        var latest = newestFirst[0];
        var counted = newestFirst.Where(finding => finding.DetectedAt > latest.DetectedAt - CountedWindow)
            .DistinctBy(finding => finding.Subject.OperationId ?? finding.EvidenceRefs[0])
            .ToArray();
        if (latest.Rule == FailedHealthChecksRule && counted.Length < RepeatedReplacements)
        {
            return null;
        }

        return OpsExternalEventMapper.AgeOneTimeEvent(latest, now) with
        {
            Id = OpsFindingId.Create(latest.Rule, latest.Subject.TargetId ?? "unknown"),
            Explanation = counted.Length == 1 ? latest.Explanation
                : $"This happened to {counted.Length} tasks within 24 hours. The latest: {latest.Explanation}",
            DetectedAt = counted[^1].DetectedAt,
            EvidenceRefs = [.. counted.SelectMany(finding => finding.EvidenceRefs)],
        };
    }

    private static bool IsPlannedStop(string stopCode)
        => stopCode is "UserInitiated" or "ServiceSchedulerInitiated" or "SpotInterruption" or "TerminationNotice";

    // The load balancer and the container runtime word this differently: "Task failed ELB health checks in (...)" and
    // "Task failed container health checks".
    private static bool IsFailedHealthCheck(string stoppedReason)
        => stoppedReason.Contains("failed", StringComparison.OrdinalIgnoreCase)
            && stoppedReason.Contains("health check", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement element, string name) => OpsExternalEventMapper.Text(element, name);
}
