// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal static class OpsWatchdogEventMapper
{
    internal static void Validate(JsonElement root)
    {
        var detail = root.GetProperty("detail");
        var stage = Text(detail, "stage");
        var observation = Text(root, "detail-type") == "Honua watchdog observation";
        if (!detail.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            Text(detail, "stackName").Length is 0 or > 128 ||
            Text(detail, "message").Length is 0 or > 16384 ||
            Text(detail, "diagnosis").Length is 0 or > 128 ||
            Text(detail, "availability") is not ("Standard" or "High") ||
            Text(detail, "severity") is not ("Info" or "Warning" or "Critical") ||
            !ValidAction(detail) || Stage(stage) is null)
        {
            throw new JsonException("Watchdog event has an unsupported schema or invalid detail.");
        }

        if (observation ? stage != "observed" || !Object(detail, "facts") :
            Text(root, "detail-type") != "Honua watchdog incident" || stage == "observed" ||
            !Guid.TryParse(Text(detail, "incidentId"), out _))
        {
            throw new JsonException("Watchdog event type, stage or incident identity is invalid.");
        }

        ValidateRecovery(detail);
    }

    internal static OpsFinding Map(JsonElement root, OpsExternalEvent externalEvent)
    {
        var detail = root.GetProperty("detail");
        var stage = Stage(Text(detail, "stage"))!;
        var resource = root.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array
            ? resources.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString()).FirstOrDefault() : null;
        return new OpsFinding
        {
            Id = OpsFindingId.Create(stage.Rule, externalEvent.Id),
            Rule = stage.Rule,
            Title = stage.Title,
            Explanation = Text(detail, "message"),
            Severity = Text(detail, "severity") switch
            {
                "Critical" => OpsFindingSeverity.Critical,
                "Warning" => OpsFindingSeverity.Warning,
                _ => OpsFindingSeverity.Info,
            },
            DetectedAt = externalEvent.OccurredAt,
            Subject = new OpsFindingSubject
            {
                TargetId = resource ?? Text(detail, "stackName"),
                OperationId = Text(detail, "incidentId") is { Length: > 0 } incident ? incident : null,
            },
            EvidenceRefs = [$"aws-event:{externalEvent.Id}"],
        };
    }

    internal static int StageOrder(OpsFinding finding) => finding.Rule switch
    {
        "watchdog-observed" => 0,
        "watchdog-probe-blocked" or "watchdog-probe-unexpected" => 1,
        "watchdog-diagnosed" => 2,
        "watchdog-action" => 3,
        "watchdog-needs-person" => 4,
        "watchdog-recovered" => 5,
        _ => 0,
    };

    private static StageTemplate? Stage(string stage) => stage switch
    {
        "observed" => new("watchdog-observed", "The outside watchdog checked the site"),
        "probe_blocked" => new("watchdog-probe-blocked", "The outside site check was blocked"),
        "probe_unexpected" => new("watchdog-probe-unexpected", "The outside site check could not verify the site"),
        "diagnosed:facts_unavailable" or "diagnosed:regional_outage" or "diagnosed:deployment_unknown" or
        "diagnosed:deploying_slow" or "diagnosed:deploying" or "diagnosed:database_stopped" or
        "diagnosed:database_unavailable" or "diagnosed:database_storage_low" or "diagnosed:server_wedged" or
        "diagnosed:tasks_unhealthy" => new("watchdog-diagnosed", "The outside watchdog assessed an unreachable site"),
        "action:requested" or "action:unknown" or "action:rate_limited" or "action:suppressed" =>
            new("watchdog-action", "The outside watchdog reported a recovery request"),
        "needs_person" => new("watchdog-needs-person", "The site needs a person to investigate"),
        "recovered" => new("watchdog-recovered", "The site is reachable again"),
        _ => null,
    };

    private static void ValidateRecovery(JsonElement detail)
    {
        if (!detail.TryGetProperty("recovery", out var recovery) || recovery.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (recovery.ValueKind != JsonValueKind.Object ||
            !recovery.TryGetProperty("durationSeconds", out var duration) ||
            duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out var seconds) || seconds < 0 ||
            !recovery.TryGetProperty("lastAction", out var action) ||
            (action.ValueKind != JsonValueKind.Null && !ValidLastAction(action)))
        {
            throw new JsonException("Watchdog recovery chronology is invalid.");
        }
    }

    private static bool ValidLastAction(JsonElement action) =>
        (Text(action, "type") is "restart" or "start_database") &&
        (Text(action, "outcome") is "requested" or "unknown") &&
        action.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Number &&
        at.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0;

    private static bool ValidAction(JsonElement detail) => detail.TryGetProperty("action", out var action) &&
        (action.ValueKind == JsonValueKind.Null ||
         (action.ValueKind == JsonValueKind.String && action.GetString() is "restart" or "start_database"));

    private static bool Object(JsonElement detail, string name) =>
        detail.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object;

    private static string Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private sealed record StageTemplate(string Rule, string Title);
}
