// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal enum OpsReleaseStage
{
    Failing,
    Failed,
    Undoing,
    Undone,
    UndoFailed,
}

// One release that ran into trouble, and every platform report that belongs to it.
internal sealed class OpsTroubledRelease(string identity, OpsPlatformReport firstReport)
{
    internal const string Rule = "ecs-deployment-failed";

    // AWS gives up on a release and starts to undo it within a few minutes of each other.
    private static readonly TimeSpan UndoStartsWithin = TimeSpan.FromMinutes(15);

    private readonly List<OpsPlatformReport> _reports = [];
    private readonly HashSet<string> _undoDeployments = new(StringComparer.Ordinal);

    internal string? DeploymentId { get; init; }

    internal string? Service { get; init; } = firstReport.Finding.Subject.TargetId;

    internal OpsReleaseStage Stage { get; private set; } = OpsReleaseStage.Failing;

    internal DateTimeOffset StageSince { get; private set; } = firstReport.At;

    internal DateTimeOffset? CompletedAt { get; set; }

    internal bool UndoneByStack { get; private set; }

    internal bool PreviousTasksStopped { get; set; }

    internal bool IsOpen => Stage is not OpsReleaseStage.Undone;

    internal bool IsBeingUndone => Stage is OpsReleaseStage.Undoing or OpsReleaseStage.UndoFailed;

    internal IEnumerable<OpsPlatformReport> Reports => _reports;

    internal bool Owns(string? deploymentId)
        => deploymentId is not null && (deploymentId == DeploymentId || _undoDeployments.Contains(deploymentId));

    internal bool IsUndoDeployment(string? deploymentId)
        => deploymentId is not null && _undoDeployments.Contains(deploymentId);

    internal void AddUndoDeployment(string deploymentId) => _undoDeployments.Add(deploymentId);

    internal void Attach(OpsPlatformReport report) => _reports.Add(report);

    internal void Absorb(OpsTroubledRelease other)
    {
        _reports.AddRange(other._reports);
        PreviousTasksStopped |= other.PreviousTasksStopped;
    }

    internal void MoveTo(OpsReleaseStage stage, OpsPlatformReport report)
    {
        Attach(report);
        UndoneByStack |= OpsReleaseFindings.IsStackReport(report.Rule);
        Stage = stage;
        StageSince = report.At;
    }

    internal OpsFinding ToFinding(DateTimeOffset now) => new()
    {
        Id = OpsFindingId.Create(Rule, identity),
        Rule = Rule,
        Severity = NeedsAPerson(now) ? OpsFindingSeverity.Critical : IsHistory(now) ? OpsFindingSeverity.Info : OpsFindingSeverity.Warning,
        Title = Stage switch
        {
            OpsReleaseStage.Failing => "A release is failing",
            OpsReleaseStage.Failed => "A release failed",
            OpsReleaseStage.Undoing when UndoTakesTooLong(now) => "A release failed and its undo has not ended",
            OpsReleaseStage.Undoing => "A release failed and is being undone",
            OpsReleaseStage.Undone => "A release failed and was undone",
            _ => "Undoing a failed release did not work",
        },
        Explanation = string.Join(' ', new[] { DescribeCause(), DescribeStage(now), DescribeService() }
            .Where(static sentence => sentence.Length > 0)),
        DetectedAt = _reports.Min(static report => report.At),
        Subject = new OpsFindingSubject { TargetId = Service, OperationId = DeploymentId },
        EvidenceRefs = [.. _reports.OrderBy(static report => report.At)
            .SelectMany(static report => report.Finding.EvidenceRefs).Distinct(StringComparer.Ordinal)],
    };

    private bool NeedsAPerson(DateTimeOffset now)
        => Stage == OpsReleaseStage.UndoFailed || UndoIsMissing(now) || UndoTakesTooLong(now);

    private bool IsHistory(DateTimeOffset now)
        => Stage == OpsReleaseStage.Undone && now >= StageSince + OpsExternalEventMapper.OneTimeEventActionableFor;

    private bool UndoTakesTooLong(DateTimeOffset now)
        => Stage == OpsReleaseStage.Undoing && now >= StageSince + OpsReleaseFindings.LongestDeployment;

    private bool UndoIsMissing(DateTimeOffset now)
        => Stage == OpsReleaseStage.Failed && now >= StageSince + UndoStartsWithin;

    private string DescribeCause()
    {
        var failedTasks = _reports.Where(report => OpsReleaseFindings.IsTaskFailure(report.Rule) && !IsUndoDeployment(report.DeploymentId))
            .OrderBy(static report => report.At).ToArray();
        if (failedTasks.Length > 0)
        {
            var latest = failedTasks[^1];
            var count = failedTasks.DistinctBy(static report => report.Finding.Subject.OperationId ?? report.Finding.EvidenceRefs[0]).Count();
            var release = latest.TaskDefinition is { } taskDefinition ? $" of {taskDefinition}" : "";
            return $"{count} new task{(count == 1 ? "" : "s")}{release} failed. {latest.Finding.Title}. {latest.Finding.Explanation}";
        }

        var reason = ServingAlarms().Any() ? "" : _reports
            .Where(static report => report.Rule != OpsReleaseFindings.StackUndoFailed && report.Reason.Length > 0)
            .Select(static report => report.Reason).FirstOrDefault() ?? "";
        return reason.Length == 0 ? "" : $"AWS reported: {OpsExternalEventMapper.AsSentence(reason)}";
    }

    private string DescribeStage(DateTimeOffset now) => Stage switch
    {
        OpsReleaseStage.Failing => "AWS gives up on the release by itself if this continues.",
        OpsReleaseStage.Failed when UndoIsMissing(now) => "AWS gave up on the release, and nothing reports that it is being undone. Check the stack and the service, then go back to the previous release or release a fix.",
        OpsReleaseStage.Failed => "AWS gave up on the release. Its stack update is undone without your help.",
        OpsReleaseStage.Undoing when UndoTakesTooLong(now) => "The previous release should be back by now, and nothing reports that it is. Check the stack in CloudFormation.",
        OpsReleaseStage.Undoing => "The previous release is being restored without your help.",
        OpsReleaseStage.Undone => "The previous release is back. Fix the cause before you release again.",
        _ => $"The previous release could not be restored.{UndoFailureReason()} A person must finish the undo in CloudFormation.",
    };

    private string UndoFailureReason()
        => _reports.LastOrDefault(static report => report.Rule == OpsReleaseFindings.StackUndoFailed) is { Reason.Length: > 0 } failure
            ? $" AWS reported: {OpsExternalEventMapper.AsSentence(failure.Reason)}" : "";

    private string DescribeService()
    {
        var alarms = ServingAlarms().Select(static report => report.Finding.Title).Distinct(StringComparer.Ordinal).ToArray();
        if (alarms.Length > 0)
        {
            return $"Requests were affected during the release: {string.Join("; ", alarms)}.";
        }

        if (PreviousTasksStopped)
        {
            return "Tasks of the previous release also stopped with an error, so the service may have run with fewer tasks.";
        }

        if (DeploymentId is null)
        {
            return "No server task and no alarm reported a problem for requests.";
        }

        return CompletedAt is null ? "The previous tasks kept serving." : "";
    }

    // Unhealthy new tasks receive no requests, so only the other serving alarms say that users were affected.
    private IEnumerable<OpsPlatformReport> ServingAlarms()
        => _reports.Where(static report => report.ServingMetric is { } metric
            && !metric.EndsWith("/UnHealthyHostCount", StringComparison.Ordinal));
}
