// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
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

    internal static OpsFinding? Map(string body)
    {
        var externalEvent = ParseEnvelope(body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (IsOfKind(root, OpsWatchdogEventMapper.IncidentKind))
        {
            return OpsWatchdogEventMapper.Map(root);
        }

        var detail = root.GetProperty("detail");
        var template = SelectTemplate(root, detail);
        if (template is null)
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
        return new OpsFinding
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
            EvidenceRefs = [$"aws-event:{externalEvent.Id}"],
        };
    }

    private static string WithReason(string explanation, string reason) => reason.Length switch
    {
        0 => explanation,
        _ when reason[^1] is '.' or '!' or '?' or '…' => $"AWS reported: {reason} {explanation}",
        _ => $"AWS reported: {reason}. {explanation}",
    };

    internal static IReadOnlyList<OpsFinding> MapRecent(IReadOnlyList<OpsExternalEvent> events, DateTimeOffset now)
        => Consolidate(MapEach(events.DistinctBy(e => e.Id), now).ToArray(), now);

    internal static IEnumerable<OpsFinding> MapEach(IEnumerable<OpsExternalEvent> events, DateTimeOffset now)
        => events.Where(e => e.OccurredAt <= now).Select(e => Map(e.Body)).OfType<OpsFinding>();

    // Turns the finding of each event into one finding per open condition.
    internal static IReadOnlyList<OpsFinding> Consolidate(IReadOnlyList<OpsFinding> mapped, DateTimeOffset now)
    {
        var findings = OpenConditions(mapped)
            .GroupBy(f => f.Id, StringComparer.Ordinal).Select(reports => FirstSeenWithLatestDetail(reports, now)).ToList();
        findings.AddRange(mapped.Where(f => StateFamily(f) is not null)
            .GroupBy(StateKey)
            .Select(g => g.OrderByDescending(f => f.DetectedAt)
                .ThenByDescending(OpsWatchdogEventMapper.StageOrder)
                .ThenByDescending(f => f.Severity).ThenBy(f => f.Id, StringComparer.Ordinal).First())
            .Where(latest => !ResolvedStateRules.Contains(latest.Rule))
            .Select(latest => AgeOneTimeEvent(latest, now)));
        var crashes = findings.Where(f => f.Rule is "ecs-task-stopped" or "ecs-task-oom")
            .Where(f => f.DetectedAt >= now - TimeSpan.FromMinutes(15) && f.DetectedAt <= now)
            .Where(f => !string.IsNullOrWhiteSpace(f.Subject.OperationId))
            .DistinctBy(f => (f.Subject.TargetId, f.Subject.OperationId))
            .GroupBy(f => f.Subject.TargetId, StringComparer.Ordinal);
        foreach (var group in crashes.Where(g => g.Count() >= 3))
        {
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create("ecs-task-crash-loop", group.Key ?? "unknown"),
                Rule = "ecs-task-crash-loop",
                Severity = OpsFindingSeverity.Critical,
                Title = "Server tasks are repeatedly stopping",
                Explanation = "At least three tasks stopped with errors in 15 minutes. Check the active deployment and stopped-task reasons before changing capacity.",
                DetectedAt = group.Max(f => f.DetectedAt),
                Subject = new OpsFindingSubject { TargetId = group.Key },
                EvidenceRefs = group.SelectMany(f => f.EvidenceRefs).ToArray(),
            });
        }

        return findings;
    }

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
        return mapped.Where(f => StateFamily(f) is null && !ConditionFixedRules.Contains(f.Rule))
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
    private static OpsFinding AgeOneTimeEvent(OpsFinding finding, DateTimeOffset now)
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
        "certificate-expiring",
        "certificate-renewal-action-required",
        "certificate-expired",
    };

    private static readonly HashSet<string> ConditionFixedRules = new(StringComparer.Ordinal)
    {
        "rds-storage-extended",
        "certificate-available",
    };

    // The later reports on the same resource that close a condition: it was fixed, or it became the worse one.
    private static readonly Dictionary<string, string[]> ClosingRules = new(StringComparer.Ordinal)
    {
        ["rds-storage"] = ["rds-storage-extended"],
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
        "image-pull-failed",
        "gp-job-failed",
        "backup-job-failed",
        "backup-copy-failed",
        "rds-failover",
        "rds-availability",
    };

    // A resource whose latest state is one of these is healthy: the event closes that resource's
    // earlier finding and stays in the event history, but is never itself an open finding.
    private static readonly HashSet<string> ResolvedStateRules = new(StringComparer.Ordinal)
    {
        "cloudwatch-alarm-recovered",
        "ecs-deployment-completed",
        "ecs-deployment-rollback-completed",
        "aws-health-event-closed",
        "rds-recovered",
    };

    private static string? StateFamily(OpsFinding finding) => finding.Rule switch
    {
        "watchdog-incident" => "watchdog-incident",
        var rule when rule.StartsWith("cloudwatch-alarm", StringComparison.Ordinal) => "cloudwatch-alarm",
        var rule when rule.StartsWith("ecs-deployment-", StringComparison.Ordinal) => "ecs-deployment",
        var rule when rule.StartsWith(HealthFamily, StringComparison.Ordinal) => HealthFamily,
        "rds-failure" or "rds-availability" or "rds-recovered" => "rds",
        _ => null,
    };

    private sealed record TemplateSelector(OpsExternalEventKind Kind, Func<JsonElement, Template?> Select);

    private static readonly TemplateSelector[] TemplateSelectors =
    [
        new(new("aws.ecs", "ECS Task State Change"), TaskTemplate),
        new(new("aws.ecs", "ECS Deployment State Change"), DeploymentTemplate),
        new(new("aws.backup", "Backup Job State Change"), detail => IsFailure(Text(detail, "state"))
            ? Warning("backup-job-failed", "A backup did not finish", "AWS Backup reported a failed, expired or aborted backup. Check the backup job and verify that a recent recovery point exists.")
            : null),
        new(new("aws.backup", "Copy Job State Change"), detail => IsFailure(Text(detail, "state"))
            ? Warning("backup-copy-failed", "A backup copy did not finish", "The backup copy failed. The source recovery point may still exist; check the destination vault and copy-job permissions.")
            : null),
        new(new("aws.batch", "Batch Job State Change"), detail => Text(detail, "status") == "FAILED"
            ? Warning("gp-job-failed", "A processing job failed", "AWS Batch reported a failed job. Check the job's stopped reason and input before retrying; no automatic retry was requested.")
            : null),
        new(new("aws.rds"), RdsTemplate),
        new(new("aws.acm", "ACM Certificate Approaching Expiration"), _ =>
            Warning("certificate-expiring", "A TLS certificate is approaching expiration", "Check the certificate's renewal status and DNS validation. Imported or customer-supplied certificates do not automatically renew through ACM.")),
        new(new("aws.acm", "ACM Certificate Renewal Action Required"), _ =>
            Warning("certificate-renewal-action-required", "A TLS certificate cannot renew without action", "ACM could not renew the certificate on its own. Check its DNS validation records or reimport the customer-supplied certificate before it expires.")),
        new(new("aws.acm", "ACM Certificate Expired"), _ =>
            new("certificate-expired", "A TLS certificate has expired", "Clients reject connections that use this certificate. Renew or reimport it and attach the new certificate to the load balancer or distribution.") { Severity = OpsFindingSeverity.Critical }),
        new(new("aws.acm", "ACM Certificate Available"), _ =>
            new("certificate-available", "A TLS certificate is ready", "ACM reports the certificate was issued, renewed or imported.") { Severity = OpsFindingSeverity.Info }),
        new(new("aws.health", "AWS Health Event"), detail => Text(detail, "statusCode") == "closed"
            ? new("aws-health-event-closed", "An AWS service health event closed", "AWS reports the health event is resolved.") { Severity = OpsFindingSeverity.Info }
            : Warning(HealthFamily, "AWS reported a service health event", "Review the AWS Health event for affected resources, timing and any required operator action.")),
        new(new("aws.ce", "Anomaly Detected"), _ =>
            Warning(OpsCostAnomaly.Rule, "AWS detected unusual spending", "Review the cost anomaly and affected services before approving any capacity or commitment changes.")),
        new(new("aws.cloudwatch", "CloudWatch Alarm State Change"), AlarmTemplate),
    ];

    internal static readonly IReadOnlyList<OpsExternalEventKind> FindingKinds =
        [OpsWatchdogEventMapper.IncidentKind, .. TemplateSelectors.Select(static selector => selector.Kind)];

    internal static bool IsOfKind(JsonElement envelope, OpsExternalEventKind kind)
        => Text(envelope, "source") == kind.Source
            && (kind.DetailType is null || Text(envelope, "detail-type") == kind.DetailType);

    private static Template? SelectTemplate(JsonElement envelope, JsonElement detail)
        => TemplateSelectors.FirstOrDefault(selector => IsOfKind(envelope, selector.Kind))?.Select(detail);

    private static Template? TaskTemplate(JsonElement detail)
    {
        if (Text(detail, "lastStatus") != "STOPPED" ||
            Text(detail, "stopCode") is "UserInitiated" or "ServiceSchedulerInitiated" or "SpotInterruption" or "TerminationNotice")
        {
            return null;
        }

        var reason = Text(detail, "stoppedReason");
        var containers = OpsPlatformEventReason.Containers(detail);
        if (reason.Contains("CannotPullContainerError", StringComparison.OrdinalIgnoreCase) ||
            containers.Any(c => Text(c, "reason").Contains("CannotPullContainerError", StringComparison.OrdinalIgnoreCase)))
        {
            return Warning("image-pull-failed", "A server image could not be pulled", "Check the image digest, registry access and task execution-role permissions. Changing task capacity will not repair registry credentials.");
        }

        if (reason.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase) || containers.Any(c => Text(c, "reason").Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase)))
        {
            return Warning("ecs-task-oom", "A server task ran out of memory", "Check task memory and workload pressure. A memory increase changes cost and requires operator approval.");
        }

        return containers.Any(c => OpsPlatformEventReason.ExitCode(c) is { } code && code != 0)
            ? Warning("ecs-task-stopped", "A server task stopped with an error", "Inspect the stopped-task reason and active deployment. Repeated failures may indicate a crash loop.")
            : null;
    }

    private static Template? DeploymentTemplate(JsonElement detail) => Text(detail, "eventName") switch
    {
        "SERVICE_DEPLOYMENT_FAILED" => new("ecs-deployment-failed", "A server deployment failed", "Inspect the ECS deployment and circuit-breaker rollback. Verify which task definition is serving before attempting another deployment.") { Severity = OpsFindingSeverity.Critical },
        "SERVICE_DEPLOYMENT_COMPLETED" => new("ecs-deployment-completed", "A server deployment completed", "ECS reports the deployment completed. Confirm the expected release is serving and that post-deployment checks pass.") { Severity = OpsFindingSeverity.Info },
        "SERVICE_DEPLOYMENT_ROLLBACK_COMPLETED" => new("ecs-deployment-rollback-completed", "A server deployment rollback completed", "ECS reports the rollback completed. Confirm the restored task definition is healthy before retrying the update.") { Severity = OpsFindingSeverity.Info },
        _ => null,
    };

    private static Template? RdsTemplate(JsonElement detail)
    {
        var categories = detail.TryGetProperty("EventCategories", out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).ToArray() : [];
        if (Text(detail, "EventID") is "RDS-EVENT-0017" or "RDS-EVENT-0218")
        {
            return new("rds-storage-extended", "The database storage was extended", "RDS reports the allocated storage change finished.") { Severity = OpsFindingSeverity.Info };
        }

        // AWS files this under "availability", but the instance stays down until its storage is extended.
        if (Text(detail, "EventID") == "RDS-EVENT-0221")
        {
            return new("rds-storage", "The database ran out of storage and shut down", "RDS stopped the instance because its storage is full. Requests that need the database fail until the storage is extended. Capacity changes require operator approval.") { Severity = OpsFindingSeverity.Critical };
        }

        // AWS files storage autoscaling limit events under "failure", though the instance remains available until storage fills.
        if (Text(detail, "EventID") is "RDS-EVENT-0223" or "RDS-EVENT-0224")
        {
            return Warning("rds-storage", "The database reached its storage autoscaling limit", "RDS stopped or paused automatic storage scaling. Review free storage and the maximum allocated storage limit; capacity changes require operator approval.");
        }

        if (categories.Contains("recovery", StringComparer.OrdinalIgnoreCase))
        {
            return new("rds-recovered", "The database recovered", "RDS reports the instance recovered.") { Severity = OpsFindingSeverity.Info };
        }

        if (categories.Contains("failure", StringComparer.OrdinalIgnoreCase))
        {
            return new("rds-failure", "The database reported a failure", "RDS reports the instance failed. Check the RDS event and instance status; requests that need the database fail until it recovers.") { Severity = OpsFindingSeverity.Critical };
        }

        if (categories.Contains("failover", StringComparer.OrdinalIgnoreCase))
        {
            return Warning("rds-failover", "The database reported a failover", "Review the RDS event and confirm connections have recovered. Avoid configuration changes while recovery is still in progress.");
        }

        if (categories.Contains("low storage", StringComparer.OrdinalIgnoreCase))
        {
            return new("rds-storage", "The database is low on storage", "Review free storage and the storage autoscaling limit. Capacity changes require operator approval.") { Severity = OpsFindingSeverity.Critical };
        }

        if (categories.Contains("availability", StringComparer.OrdinalIgnoreCase))
        {
            return Warning("rds-availability", "The database restarted or shut down", "RDS reports the instance stopped, restarted or shut down. Confirm it is available and that connections have recovered.");
        }

        return categories.Any(c => c is "maintenance" or "notification" or "configuration change")
            ? new("rds-maintenance", "The database reported maintenance or a configuration event", "Review the RDS event and maintenance window for scheduled work or required operator action.") { Severity = OpsFindingSeverity.Info }
            : null;
    }

    private static Template? AlarmTemplate(JsonElement detail)
    {
        var state = detail.TryGetProperty("state", out var value) ? Text(value, "value") : "";
        return state switch
        {
            "ALARM" => Warning("cloudwatch-alarm", "An infrastructure alarm is active", "Review the CloudWatch alarm's metric, threshold and affected resource. The alarm does not authorize an automatic configuration change."),
            "OK" => new("cloudwatch-alarm-recovered", "An infrastructure alarm recovered", "CloudWatch reports the alarm returned to OK. Review the preceding event if failures continue.") { Severity = OpsFindingSeverity.Info },
            "INSUFFICIENT_DATA" => Warning("cloudwatch-alarm-no-data", "An infrastructure alarm has insufficient data", "CloudWatch cannot evaluate this alarm. Check metric publication and alarm configuration."),
            _ => null,
        };
    }

    private static string Resource(JsonElement root, JsonElement detail)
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

    private static Template Warning(string rule, string title, string explanation) => new(rule, title, explanation);

    private sealed record Template(string Rule, string Title, string Explanation)
    {
        public OpsFindingSeverity Severity { get; init; } = OpsFindingSeverity.Warning;
    }
}
