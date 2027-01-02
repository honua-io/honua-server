// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Follows the releases through the platform's reports in the order they happened, so that one failed release is one
// finding however many tasks, alarms, deployments and stack updates report it.
internal sealed class OpsReleaseFindings
{
    internal const string DeploymentStarted = "ecs-deployment-started";
    internal const string DeploymentCompleted = "ecs-deployment-completed";
    internal const string DeploymentUndone = "ecs-deployment-rollback-completed";
    internal const string StackUndoStarted = "cloudformation-update-rollback-started";
    internal const string StackUndone = "cloudformation-update-rollback";
    internal const string StackUndoFailed = "cloudformation-update-rollback-failed";
    internal const string StackUpdated = "cloudformation-update-complete";
    internal const string ActiveAlarm = "cloudwatch-alarm";

    private const int UnhealthyTasksOfAFailingRelease = 2;

    // ECS can report a deployment as completed in the same moment in which an alarm makes CloudFormation undo it.
    private static readonly TimeSpan CompletionSettles = TimeSpan.FromMinutes(2);

    // Alarms look back over several minutes, so they still rise and recover after the previous release is back.
    private static readonly TimeSpan AlarmsSettle = TimeSpan.FromMinutes(15);

    // CloudFormation waits at most three hours for a service, so the end of an older deployment was not reported.
    internal static readonly TimeSpan LongestDeployment = TimeSpan.FromHours(3);

    private sealed record RunningDeployment(string Id, string? Service, List<OpsPlatformReport> UnhealthyTasks)
    {
        public required DateTimeOffset StartedAt { get; init; }
    }

    private readonly List<RunningDeployment> _running = [];
    private readonly List<OpsTroubledRelease> _releases = [];
    private readonly Dictionary<string, OpsPlatformReport> _activeServingAlarms = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completedDeployments = new(StringComparer.Ordinal);
    private readonly HashSet<OpsPlatformReport> _covered = new(ReferenceEqualityComparer.Instance);
    private readonly List<OpsPlatformReport> _taskFailuresOfNoRelease = [];
    private RunningDeployment? _lastCompleted;
    private DateTimeOffset _lastCompletedAt;

    private OpsReleaseFindings()
    {
    }

    internal static OpsReleaseFindings Follow(IEnumerable<OpsPlatformReport> reports, DateTimeOffset now)
    {
        var history = new OpsReleaseFindings();
        foreach (var report in reports.OrderBy(static report => report.At).ThenBy(static report => OrderWithinAMoment(report.Rule)))
        {
            history.Read(report);
        }

        history.Settle(now);
        return history;
    }

    internal IEnumerable<OpsFinding> Open(DateTimeOffset now) => _releases.Select(release => release.ToFinding(now));

    internal bool Covers(OpsPlatformReport report) => IsReleaseReport(report.Rule) || _covered.Contains(report);

    internal bool HadCompleted(string? deploymentId) => deploymentId is not null && _completedDeployments.Contains(deploymentId);

    internal static bool IsTaskFailure(string rule) => OpsTaskStopFindings.Covers(rule) || rule == OpsTaskStopFindings.ImagePullRule;

    internal static bool IsStackReport(string rule) => rule.StartsWith("cloudformation-update", StringComparison.Ordinal);

    private static bool IsReleaseReport(string rule)
        => IsStackReport(rule) || rule.StartsWith("ecs-deployment-", StringComparison.Ordinal);

    private static int OrderWithinAMoment(string rule) => rule switch
    {
        DeploymentStarted => 0,
        OpsTroubledRelease.Rule => 2,
        StackUndoStarted => 3,
        DeploymentCompleted or DeploymentUndone => 4,
        StackUndone or StackUndoFailed or StackUpdated => 5,
        _ => 1,
    };

    private void Read(OpsPlatformReport report)
    {
        CloseCompleted(report.At);
        _running.RemoveAll(running => report.At > running.StartedAt + LongestDeployment);
        switch (report.Rule)
        {
            case DeploymentStarted:
                ReadStarted(report);
                break;
            case OpsTroubledRelease.Rule:
                ReadFailed(report);
                break;
            case DeploymentCompleted:
                ReadCompleted(report);
                break;
            case DeploymentUndone:
                _releases.Find(release => release.Service == report.Finding.Subject.TargetId)?.MoveTo(OpsReleaseStage.Undone, report);
                break;
            case StackUndoStarted:
                ReleaseOfStack(report).MoveTo(OpsReleaseStage.Undoing, report);
                break;
            case StackUndone:
                ReleaseOfStack(report).MoveTo(OpsReleaseStage.Undone, report);
                break;
            case StackUndoFailed:
                ReleaseOfStack(report).MoveTo(OpsReleaseStage.UndoFailed, report);
                break;
            case StackUpdated:
                _releases.ToList().ForEach(Close);
                break;
            case var rule when IsTaskFailure(rule):
                ReadTaskFailure(report);
                break;
            case var rule when rule.StartsWith(ActiveAlarm, StringComparison.Ordinal):
                ReadAlarm(report);
                break;
        }
    }

    private void ReadStarted(OpsPlatformReport report)
    {
        if (report.DeploymentId is not { } deploymentId)
        {
            return;
        }

        var service = report.Finding.Subject.TargetId;
        _running.RemoveAll(running => running.Service == service);
        _running.Add(new RunningDeployment(deploymentId, service, []) { StartedAt = report.At });
        if (_releases.Find(static release => release.IsBeingUndone) is { } undone)
        {
            undone.AddUndoDeployment(deploymentId);
        }
        else if (_releases.Find(release => release.Service == service && release.Stage == OpsReleaseStage.Failing) is { } replaced)
        {
            Close(replaced);
        }
    }

    private void ReadFailed(OpsPlatformReport report)
    {
        _running.RemoveAll(running => running.Id == report.DeploymentId);
        var release = _releases.Find(candidate => candidate.Owns(report.DeploymentId))
            ?? Begin(report, report.DeploymentId, report.Finding.Subject.TargetId);
        if (release.IsUndoDeployment(report.DeploymentId))
        {
            release.MoveTo(OpsReleaseStage.UndoFailed, report);
        }
        else if (release.Stage == OpsReleaseStage.Failing)
        {
            release.MoveTo(OpsReleaseStage.Failed, report);
        }
        else
        {
            release.Attach(report);
        }
    }

    private void ReadCompleted(OpsPlatformReport report)
    {
        var service = report.Finding.Subject.TargetId;
        if (report.DeploymentId is { } deploymentId)
        {
            _completedDeployments.Add(deploymentId);
            _lastCompleted = _running.Find(running => running.Id == deploymentId);
            _lastCompletedAt = report.At;
            _running.RemoveAll(running => running.Id == deploymentId);
        }

        if (_releases.Find(candidate => candidate.Service == service) is not { } release)
        {
            return;
        }

        if (release.DeploymentId is not null && release.DeploymentId == report.DeploymentId)
        {
            release.CompletedAt = report.At;
        }
        else if (release.Stage == OpsReleaseStage.Failed || (release.Stage == OpsReleaseStage.Undone && !release.UndoneByStack))
        {
            Close(release);
        }
    }

    private void ReadTaskFailure(OpsPlatformReport report)
    {
        var release = _releases.Find(candidate => candidate.Owns(report.DeploymentId));
        if (release is null && _running.Find(candidate => candidate.Id == report.DeploymentId) is { } running)
        {
            if (report.Rule == OpsTaskStopFindings.FailedHealthChecksRule)
            {
                running.UnhealthyTasks.Add(report);
                if (running.UnhealthyTasks.Count < UnhealthyTasksOfAFailingRelease)
                {
                    return;
                }
            }

            release = Begin(report, running.Id, running.Service);
        }

        if (release is not null && !(release.IsUndoDeployment(report.DeploymentId) && HadCompleted(report.DeploymentId)))
        {
            Cover(release, report);
            return;
        }

        _taskFailuresOfNoRelease.Add(report);
        foreach (var open in _releases.Where(static candidate => candidate.IsOpen))
        {
            open.PreviousTasksStopped = true;
        }
    }

    private void ReadAlarm(OpsPlatformReport report)
    {
        var alarm = report.Finding.Subject.TargetId ?? "";
        if (report.Rule != ActiveAlarm || report.ServingMetric is null)
        {
            _activeServingAlarms.Remove(alarm);
            return;
        }

        _activeServingAlarms[alarm] = report;
        var release = _releases.Find(candidate => candidate.Stage is OpsReleaseStage.Failing or OpsReleaseStage.Undoing
            || report.At <= candidate.StageSince + AlarmsSettle)
            ?? (_running.Count > 0 ? Begin(report, _running[^1].Id, _running[^1].Service) : null);
        if (release is not null)
        {
            Cover(release, report);
        }
    }

    // A stack update covers every service, so all releases that are in trouble when it is undone are the same one.
    private OpsTroubledRelease ReleaseOfStack(OpsPlatformReport report)
    {
        var open = _releases.Where(static release => release.IsOpen).ToArray();
        if (open.Length == 0)
        {
            return BeginForStack(report);
        }

        foreach (var duplicate in open.Skip(1))
        {
            open[0].Absorb(duplicate);
            _releases.Remove(duplicate);
        }

        return open[0];
    }

    private OpsTroubledRelease BeginForStack(OpsPlatformReport report)
    {
        _releases.ToList().ForEach(Close);
        var completed = _lastCompletedAt >= report.At - CompletionSettles ? _lastCompleted : null;
        var deployment = completed ?? _running.LastOrDefault();
        var release = Begin(report, deployment?.Id, deployment?.Service ?? report.Finding.Subject.TargetId);
        release.CompletedAt = completed is null ? null : _lastCompletedAt;
        foreach (var alarm in _activeServingAlarms.Values.Where(alarm => alarm.At >= report.At - AlarmsSettle))
        {
            Cover(release, alarm);
        }

        return release;
    }

    private OpsTroubledRelease Begin(OpsPlatformReport report, string? deploymentId, string? service)
    {
        if (_releases.Find(candidate => candidate.Service == service) is { } replaced)
        {
            Close(replaced);
        }

        var release = new OpsTroubledRelease(deploymentId ?? report.Finding.Id, report)
        {
            DeploymentId = deploymentId,
            Service = service,
        };
        _releases.Add(release);
        foreach (var unhealthy in _running.Where(running => running.Id == deploymentId).SelectMany(static running => running.UnhealthyTasks))
        {
            Cover(release, unhealthy);
        }

        // The start of a deployment is not always reported, so its first failed tasks can arrive before its failure.
        foreach (var earlier in _taskFailuresOfNoRelease.Where(task => task.DeploymentId == deploymentId && deploymentId is not null && !HadCompleted(deploymentId)))
        {
            Cover(release, earlier);
        }

        return release;
    }

    private void Cover(OpsTroubledRelease release, OpsPlatformReport report)
    {
        if (_covered.Add(report))
        {
            release.Attach(report);
        }
    }

    private void Settle(DateTimeOffset now)
    {
        CloseCompleted(now);
        foreach (var release in _releases.Where(release => !release.IsOpen && now > release.StageSince + AlarmsSettle))
        {
            UncoverAlarms(release);
        }
    }

    private void CloseCompleted(DateTimeOffset at)
        => _releases.FindAll(release => release.Stage == OpsReleaseStage.Failing && at > release.CompletedAt + CompletionSettles)
            .ForEach(Close);

    private void Close(OpsTroubledRelease release)
    {
        _releases.Remove(release);
        UncoverAlarms(release);
        if (release is { Stage: OpsReleaseStage.Failing, CompletedAt: not null })
        {
            _covered.ExceptWith(release.Reports.Where(static report => OpsTaskStopFindings.StoppedWhileRunning(report.Rule)));
        }
    }

    // An alarm that outlasts its release is a problem of its own.
    private void UncoverAlarms(OpsTroubledRelease release)
        => _covered.ExceptWith(release.Reports.Where(static report => report.ServingMetric is not null));
}
