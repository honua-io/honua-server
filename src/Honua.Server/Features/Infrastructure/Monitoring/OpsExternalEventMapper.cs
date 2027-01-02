// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal static class OpsExternalEventMapper
{
    internal static OpsExternalEvent Parse(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > 262144)
        {
            throw new JsonException("Ops event exceeds the 256 KiB limit.");
        }

        return ParseEnvelope(body);
    }

    private static OpsExternalEvent ParseEnvelope(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var id = Text(root, "id");
        var timestamp = Text(root, "time");
        if (id.Length is 0 or > 128 || Text(root, "source").Length == 0 ||
            Text(root, "detail-type").Length == 0 ||
            !root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.Object ||
            !DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var occurredAt))
        {
            throw new JsonException("Ops event requires an id, source, detail-type, UTC time and object detail.");
        }

        return new OpsExternalEvent(id, occurredAt.ToUniversalTime(), body);
    }

    internal static string EvidenceOf(OpsExternalEvent externalEvent) => $"aws-event:{externalEvent.Id}";

    internal static OpsFinding? Map(string body) => Read(body)?.Finding;

    private static OpsPlatformReport? Read(string body)
    {
        var externalEvent = ParseEnvelope(body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (IsOfKind(root, OpsWatchdogEventMapper.IncidentKind))
        {
            return OpsWatchdogEventMapper.Map(root) is { } incident ? new OpsPlatformReport(incident) : null;
        }

        var detail = root.GetProperty("detail");
        if (SelectTemplate(root, detail) is not { } template)
        {
            return null;
        }

        var costAnomaly = template.Rule == OpsCostAnomaly.Rule ? OpsCostAnomaly.Read(detail) : null;
        var targetId = costAnomaly is { Service.Length: > 0 } ? costAnomaly.Service : Resource(root, detail);
        var healthEventArn = template.Rule.StartsWith(HealthFamily, StringComparison.Ordinal) ? Text(detail, "eventArn") : "";
        var sourceEventId = healthEventArn.Length > 0 ? healthEventArn
            : costAnomaly is { AnomalyId.Length: > 0 } ? costAnomaly.AnomalyId
            : ResourceConditionRules.Contains(template.Rule) && targetId != Text(root, "source") ? targetId
            : externalEvent.Id;
        var operationId = Text(detail, "taskArn") is { Length: > 0 } taskArn ? taskArn
            : healthEventArn.Length > 0 ? healthEventArn : null;
        var finding = new OpsFinding
        {
            // Every report of one health event, cost anomaly or resource condition shares an id, so the open
            // finding keeps its reminder episode.
            Id = OpsFindingId.Create(template.Rule, sourceEventId),
            Rule = template.Rule,
            Severity = template.Severity,
            Title = template.Title,
            Explanation = costAnomaly?.Explanation ?? WithReason(template.Explanation, OpsPlatformEventReason.Read(detail)),
            DetectedAt = externalEvent.OccurredAt,
            Subject = new OpsFindingSubject { TargetId = targetId, OperationId = operationId },
            EvidenceRefs = [EvidenceOf(externalEvent)],
        };
        return Describe(finding, detail);
    }

    private static OpsPlatformReport Describe(OpsFinding finding, JsonElement detail) => new(finding)
    {
        Reason = OpsPlatformEventReason.Read(detail),
        DeploymentId = DeploymentId(detail),
        TaskDefinition = Text(detail, "taskDefinitionArn") is { Length: > 0 } taskDefinition ? taskDefinition[(taskDefinition.LastIndexOf('/') + 1)..] : null,
        ServingMetric = ServingMetric(detail),
    };

    // A deployment names itself; a task names the deployment that started it.
    private static string? DeploymentId(JsonElement detail)
        => Text(detail, "deploymentId") is { Length: > 0 } own ? own
            : Text(detail, "startedBy") is var startedBy && startedBy.StartsWith("ecs-svc/", StringComparison.Ordinal) ? startedBy : null;

    // Only the load balancer and the distribution measure requests, which is what a release can break.
    private static string? ServingMetric(JsonElement detail)
    {
        if (!detail.TryGetProperty("configuration", out var configuration) || configuration.ValueKind != JsonValueKind.Object ||
            !configuration.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return metrics.EnumerateArray()
            .Select(static metric => Property(Property(metric, "metricStat"), "metric"))
            .Where(static metric => Text(metric, "namespace") is "AWS/ApplicationELB" or "AWS/CloudFront")
            .Select(static metric => $"{Text(metric, "namespace")}/{Text(metric, "name")}")
            .FirstOrDefault();
    }

    internal static JsonElement Property(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string WithReason(string explanation, string reason)
        => reason.Length == 0 ? explanation : $"AWS reported: {AsSentence(reason)} {explanation}";

    internal static string AsSentence(string text) => text[^1] is '.' or '!' or '?' or '…' ? text : text + ".";

    internal static IReadOnlyList<OpsFinding> MapRecent(IReadOnlyList<OpsExternalEvent> events, DateTimeOffset now)
        => Consolidate(MapEach(events.DistinctBy(e => e.Id), now).ToArray(), now);

    internal static IEnumerable<OpsPlatformReport> MapEach(IEnumerable<OpsExternalEvent> events, DateTimeOffset now)
        => events.Where(e => e.OccurredAt <= now).Select(e => Read(e.Body)).OfType<OpsPlatformReport>();

    // Turns the finding of each event into one finding per open condition, and the events of one incident into one finding.
    internal static IReadOnlyList<OpsFinding> Consolidate(IReadOnlyList<OpsPlatformReport> reports, DateTimeOffset now)
    {
        var releases = OpsReleaseFindings.Follow(reports, now);
        var failovers = OpsFailoverFindings.Follow(reports);
        var partOfAnIncident = failovers.SelectMany(static failover => failover).Concat(reports.Where(releases.Covers))
            .Select(static report => report.Finding.EvidenceRefs[0]).ToHashSet(StringComparer.Ordinal);
        var mapped = reports.Where(report => report.Rule != OpsFailoverFindings.Rule
                && (StateFamily(report.Finding) is not null || !partOfAnIncident.Contains(report.Finding.EvidenceRefs[0])))
            .Select(report => OpsTaskStopFindings.DescribeCapacity(report, releases))
            .ToArray();
        var findings = OpenConditions(mapped)
            .GroupBy(f => f.Id, StringComparer.Ordinal).Select(reports => FirstSeenWithLatestDetail(reports, now)).ToList();
        findings.AddRange(mapped.Where(f => StateFamily(f) is not null)
            .GroupBy(StateKey)
            .Select(SelectLatestStateFinding)
            .Where(latest => !ResolvedStateRules.Contains(latest.Rule) && !partOfAnIncident.Contains(latest.EvidenceRefs[0]))
            .Select(latest => AgeOneTimeEvent(latest, now)));
        findings.AddRange(OpsTaskStopFindings.Open(mapped, now));
        findings.AddRange(releases.Open(now));
        findings.AddRange(failovers.Select(failover => OpsFailoverFindings.ToFinding(failover, now)));
        return findings;
    }

    private static OpsFinding SelectLatestStateFinding(IGrouping<(string? Family, string? TargetId, string? IncidentId), OpsFinding> group)
        => group.OrderByDescending(f => f.DetectedAt)
            .ThenByDescending(OpsWatchdogEventMapper.StageOrder)
            .ThenByDescending(f => f.Severity)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .First();

    // One health event names a different first resource in each update, so its event identity alone groups it.
    private static (string? Family, string? TargetId, string? IncidentId) StateKey(OpsFinding finding)
        => StateFamily(finding) switch
        {
            HealthFamily when finding.Subject.OperationId is { } eventArn => (HealthFamily, null, eventArn),
            "watchdog-incident" => ("watchdog-incident", finding.Subject.TargetId, finding.Subject.OperationId),
            var family => (family, finding.Subject.TargetId, null),
        };

    // Findings without a state family, minus those a later report on the same resource closed.
    private static IEnumerable<OpsFinding> OpenConditions(IReadOnlyList<OpsFinding> mapped)
    {
        var latest = mapped.GroupBy(f => (f.Rule, f.Subject.TargetId))
            .ToDictionary(reports => reports.Key, reports => reports.Max(f => f.DetectedAt));
        return mapped.Where(f => StateFamily(f) is null && !ConditionFixedRules.Contains(f.Rule) && !OpsTaskStopFindings.Covers(f.Rule))
            .Where(f => !ClosingRules.GetValueOrDefault(f.Rule, []).Any(closing =>
                latest.TryGetValue((closing, f.Subject.TargetId), out var closedAt) && closedAt >= f.DetectedAt));
    }

    // Repeated reports of one open condition are one finding: the latest detail at the worst reported severity, dated
    // from the first report. Only a report that closes the condition lowers the severity, never a milder report of it.
    private static OpsFinding FirstSeenWithLatestDetail(IEnumerable<OpsFinding> reports, DateTimeOffset now)
    {
        var ordered = reports.OrderBy(f => f.DetectedAt).ToArray();
        var latestOfWorst = ordered.OrderBy(f => f.Severity).ThenBy(f => f.DetectedAt).Last();
        return AgeOneTimeEvent(latestOfWorst, now) with
        {
            DetectedAt = ordered[0].DetectedAt,
            EvidenceRefs = ordered.SelectMany(f => f.EvidenceRefs).Distinct(StringComparer.Ordinal).ToArray(),
        };
    }

    // An informational one-time event stays actionable for a day; after that it is history, not a reason to remind.
    internal static OpsFinding AgeOneTimeEvent(OpsFinding finding, DateTimeOffset now)
        => finding.Severity > OpsFindingSeverity.Info
            && (OneTimeRules.Contains(finding.Rule) ? OneTimeEventActionableFor
                : finding.Rule == "certificate-expiring" ? DailyReportActionableFor
                : (TimeSpan?)null) is { } actionableFor
            && finding.DetectedAt <= now - actionableFor
            ? finding with { Severity = OpsFindingSeverity.Info }
            : finding;

    internal static readonly TimeSpan OneTimeEventActionableFor = TimeSpan.FromHours(24);

    // ACM reports an expiring certificate every day until it is renewed; one missed day is not a renewal.
    internal static readonly TimeSpan DailyReportActionableFor = TimeSpan.FromHours(48);

    private const string HealthFamily = "aws-health-event";

    // A lasting condition of the resource the event names: every report of it is the same finding.
    private static readonly HashSet<string> ResourceConditionRules = new(StringComparer.Ordinal)
    {
        "image-pull-failed",
        "rds-storage",
        "rds-key-inaccessible",
        "certificate-expiring",
        "certificate-renewal-action-required",
        "certificate-expired",
    };

    private static readonly HashSet<string> ConditionFixedRules = new(StringComparer.Ordinal)
    {
        "rds-storage-extended",
        "rds-key-accessible",
        "rds-deleted",
        "certificate-available",
    };

    // The later reports on the same resource that close a condition: it was fixed, or it became the worse one.
    private static readonly Dictionary<string, string[]> ClosingRules = new(StringComparer.Ordinal)
    {
        ["rds-storage"] = ["rds-storage-extended"],
        ["rds-key-inaccessible"] = ["rds-key-accessible", "rds-deleted"],
        ["certificate-expiring"] = ["certificate-available", "certificate-expired"],
        ["certificate-renewal-action-required"] = ["certificate-available", "certificate-expired"],
        ["certificate-expired"] = ["certificate-available"],
    };

    private static readonly HashSet<string> OneTimeRules = new(StringComparer.Ordinal)
    {
        HealthFamily,
        OpsCostAnomaly.Rule,
        "ecs-task-oom",
        "ecs-task-stopped",
        "ecs-task-start-failed",
        "ecs-task-unhealthy",
        "image-pull-failed",
        "gp-job-failed",
        "backup-job-failed",
        "backup-copy-failed",
        OpsFailoverFindings.Rule,
        OpsFailoverFindings.RestartRule,
    };

    // A resource whose latest state is one of these is healthy: the event closes that resource's
    // earlier finding and stays in the event history, but is never itself an open finding.
    private static readonly HashSet<string> ResolvedStateRules = new(StringComparer.Ordinal)
    {
        "cloudwatch-alarm-recovered",
        "aws-health-event-closed",
        "rds-recovered",
    };

    // Such a finding lists only its latest report as evidence, and all reports of the incident share its id.
    internal static bool FollowsOneIncident(OpsFinding finding)
        => StateFamily(finding) is HealthFamily or OpsWatchdogEventMapper.Rule;

    private static string? StateFamily(OpsFinding finding) => finding.Rule switch
    {
        "watchdog-incident" => "watchdog-incident",
        var rule when rule.StartsWith("cloudwatch-alarm", StringComparison.Ordinal) => "cloudwatch-alarm",
        var rule when rule.StartsWith(HealthFamily, StringComparison.Ordinal) => HealthFamily,
        "rds-failure" or "rds-availability" or "rds-recovered" => "rds",
        _ => null,
    };

    private sealed record TemplateSelector(OpsExternalEventKind Kind, Func<JsonElement, OpsExternalEventTemplate?> Select);

    private static readonly TemplateSelector[] TemplateSelectors =
    [
        new(new("aws.ecs", "ECS Task State Change"), OpsTaskStopFindings.Template),
        new(new("aws.ecs", "ECS Deployment State Change"), DeploymentTemplate),
        new(new("aws.cloudformation", "CloudFormation Stack Status Change"), StackUpdateTemplate),
        new(new("aws.backup", "Backup Job State Change"), detail => IsFailure(Text(detail, "state"))
            ? Warning("backup-job-failed", "A backup did not finish", "AWS Backup reported a failed, expired or aborted backup. Check the backup job and verify that a recent recovery point exists.")
            : null),
        new(new("aws.backup", "Copy Job State Change"), detail => IsFailure(Text(detail, "state"))
            ? Warning("backup-copy-failed", "A backup copy did not finish", "The backup copy failed. The source recovery point may still exist; check the destination vault and copy-job permissions.")
            : null),
        new(new("aws.batch", "Batch Job State Change"), BatchJobTemplate),
        new(OpsExternalEventKind.Database, OpsDatabaseEventTemplates.Select),
        new(new("aws.acm", "ACM Certificate Approaching Expiration"), _ =>
            Warning("certificate-expiring", "A TLS certificate is approaching expiration", "Check the certificate's renewal status and DNS validation. Imported or customer-supplied certificates do not automatically renew through ACM.")),
        new(new("aws.acm", "ACM Certificate Renewal Action Required"), _ =>
            Warning("certificate-renewal-action-required", "A TLS certificate cannot renew without action", "ACM could not renew the certificate on its own. Check its DNS validation records or reimport the customer-supplied certificate before it expires.")),
        new(new("aws.acm", "ACM Certificate Expired"), _ =>
            OpsExternalEventTemplate.Critical("certificate-expired", "A TLS certificate has expired", "Clients reject connections that use this certificate. Renew or reimport it and attach the new certificate to the load balancer or distribution.")),
        new(new("aws.acm", "ACM Certificate Available"), _ =>
            OpsExternalEventTemplate.Info("certificate-available", "A TLS certificate is ready", "ACM reports the certificate was issued, renewed or imported.")),
        new(new("aws.health", "AWS Health Event"), detail => Text(detail, "statusCode") == "closed"
            ? OpsExternalEventTemplate.Info("aws-health-event-closed", "An AWS service health event closed", "AWS reports the health event is resolved.")
            : Warning(HealthFamily, "AWS reported a service health event", "Review the AWS Health event for affected resources, timing and any required operator action.")),
        new(new("aws.ce", "Anomaly Detected"), _ =>
            Warning(OpsCostAnomaly.Rule, "AWS detected unusual spending", "Review the cost anomaly and affected services before approving any capacity or commitment changes.")),
        new(OpsExternalEventKind.CloudWatchAlarm, AlarmTemplate),
    ];

    internal static readonly IReadOnlyList<OpsExternalEventKind> FindingKinds =
        [OpsWatchdogEventMapper.IncidentKind, .. TemplateSelectors.Select(static selector => selector.Kind)];

    internal static bool IsOfKind(JsonElement envelope, OpsExternalEventKind kind)
        => Text(envelope, "source") == kind.Source
            && (kind.DetailType is null || Text(envelope, "detail-type") == kind.DetailType);

    private static OpsExternalEventTemplate? SelectTemplate(JsonElement envelope, JsonElement detail)
        => TemplateSelectors.FirstOrDefault(selector => IsOfKind(envelope, selector.Kind))?.Select(detail);

    // The failed-jobs finding covers the jobs this server submitted: it knows which were cancelled or succeeded on a retry.
    private static OpsExternalEventTemplate? BatchJobTemplate(JsonElement detail)
        => Text(detail, "status") != "FAILED" || IsCancelled(detail) || IsSubmittedByThisServer(detail)
            ? null
            : Warning("gp-job-failed", "A processing job failed", "AWS Batch reported a failed job. Check the job's input before retrying; no automatic retry was requested.");

    private static bool IsCancelled(JsonElement detail)
        => detail.TryGetProperty("isCancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True
            || Text(detail, "statusReason").Contains(ExecutionJobCancellation.ProviderReason, StringComparison.Ordinal);

    private static bool IsSubmittedByThisServer(JsonElement detail)
        => detail.TryGetProperty("container", out var container) && container.ValueKind == JsonValueKind.Object
            && container.TryGetProperty("environment", out var environment) && environment.ValueKind == JsonValueKind.Array
            && environment.EnumerateArray().Any(variable => Text(variable, "name") == ExecutionWorkerLaunch.OperationIdVariable);

    private static OpsExternalEventTemplate? DeploymentTemplate(JsonElement detail) => Text(detail, "eventName") switch
    {
        "SERVICE_DEPLOYMENT_IN_PROGRESS" => OpsExternalEventTemplate.Info(OpsReleaseFindings.DeploymentStarted, "A server deployment started", "ECS reports the deployment is in progress."),
        "SERVICE_DEPLOYMENT_FAILED" => OpsExternalEventTemplate.Critical(OpsTroubledRelease.Rule, "A server deployment failed", "Inspect the ECS deployment and circuit-breaker rollback. Verify which task definition is serving before attempting another deployment."),
        "SERVICE_DEPLOYMENT_COMPLETED" => OpsExternalEventTemplate.Info(OpsReleaseFindings.DeploymentCompleted, "A server deployment completed", "ECS reports the deployment completed. Confirm the expected release is serving and that post-deployment checks pass."),
        "SERVICE_DEPLOYMENT_ROLLBACK_COMPLETED" => OpsExternalEventTemplate.Info(OpsReleaseFindings.DeploymentUndone, "A server deployment rollback completed", "ECS reports the rollback completed. Confirm the restored task definition is healthy before retrying the update."),
        _ => null,
    };

    private static OpsExternalEventTemplate? StackUpdateTemplate(JsonElement detail)
    {
        var status = Text(Property(detail, "status-details"), "status");
        return status switch
        {
            "UPDATE_ROLLBACK_IN_PROGRESS" => OpsExternalEventTemplate.Info(
                OpsReleaseFindings.StackUndoStarted,
                "A stack update is being undone",
                "CloudFormation is rolling back the stack update."),
            "UPDATE_ROLLBACK_COMPLETE" => Warning(
                OpsReleaseFindings.StackUndone,
                "A stack update was undone",
                "CloudFormation rolled back the stack update. Review the cause before retrying."),
            "UPDATE_ROLLBACK_FAILED" => OpsExternalEventTemplate.Critical(
                OpsReleaseFindings.StackUndoFailed,
                "Undoing a stack update failed",
                "CloudFormation could not complete the stack rollback. Operator intervention is required."),
            "UPDATE_COMPLETE" => OpsExternalEventTemplate.Info(
                OpsReleaseFindings.StackUpdated,
                "A stack update completed",
                "CloudFormation reports the stack update completed."),
            _ => null,
        };
    }

    private static OpsExternalEventTemplate? AlarmTemplate(JsonElement detail)
    {
        var name = OpsPlatformEventReason.Clean(Text(detail, "alarmName"));
        var alarm = name.Length == 0 ? "An infrastructure alarm" : $"Alarm {name}";
        var configuration = detail.TryGetProperty("configuration", out var value) ? value : default;
        var description = OpsPlatformEventReason.Clean(Text(configuration, "description"));
        var purpose = description.Length == 0 ? "" : $"The alarm's description: {AsSentence(description)} ";
        var state = detail.TryGetProperty("state", out var current) ? Text(current, "value") : "";
        return state switch
        {
            "ALARM" => Warning(OpsReleaseFindings.ActiveAlarm, $"{alarm} is active", $"{purpose}Review the CloudWatch alarm's metric, threshold and affected resource. The alarm does not authorize an automatic configuration change."),
            "OK" => OpsExternalEventTemplate.Info("cloudwatch-alarm-recovered", $"{alarm} recovered", "CloudWatch reports the alarm returned to OK. Review the preceding event if failures continue."),
            "INSUFFICIENT_DATA" => Warning("cloudwatch-alarm-no-data", $"{alarm} has insufficient data", $"{purpose}CloudWatch cannot evaluate this alarm. Check metric publication and alarm configuration."),
            _ => null,
        };
    }

    internal static string Resource(JsonElement root, JsonElement detail)
    {
        var group = Text(detail, "group");
        if (group.StartsWith("service:", StringComparison.Ordinal) && Text(detail, "clusterArn") is { Length: > 0 } cluster)
        {
            return $"{cluster}/{group}";
        }

        return root.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array
            ? resources.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).FirstOrDefault() ?? Text(root, "source")
            : Text(root, "source");
    }

    private static bool IsFailure(string state) => state is "FAILED" or "EXPIRED" or "ABORTED";

    internal static string Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static OpsExternalEventTemplate Warning(string rule, string title, string explanation) => new(rule, title, explanation);
}
