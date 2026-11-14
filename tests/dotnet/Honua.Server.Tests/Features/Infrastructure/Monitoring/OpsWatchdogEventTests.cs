// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsWatchdogEventTests
{
    [UnitTheory]
    [InlineData("observed", "Info", "watchdog-observed")]
    [InlineData("probe_blocked", "Warning", "watchdog-probe-blocked")]
    [InlineData("probe_unexpected", "Warning", "watchdog-probe-unexpected")]
    [InlineData("diagnosed:facts_unavailable", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:regional_outage", "Warning", "watchdog-diagnosed")]
    [InlineData("diagnosed:deployment_unknown", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:deploying_slow", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:deploying", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:database_stopped", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:database_unavailable", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:database_storage_low", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:server_wedged", "Critical", "watchdog-diagnosed")]
    [InlineData("diagnosed:tasks_unhealthy", "Critical", "watchdog-diagnosed")]
    [InlineData("action:requested", "Warning", "watchdog-action")]
    [InlineData("action:unknown", "Critical", "watchdog-action")]
    [InlineData("action:rate_limited", "Critical", "watchdog-action")]
    [InlineData("action:suppressed", "Warning", "watchdog-action")]
    [InlineData("needs_person", "Critical", "watchdog-needs-person")]
    [InlineData("recovered", "Info", "watchdog-recovered")]
    [Operation(Operations.TestInfrastructure)]
    public void ValidStage_MapsPlainLanguageAndSeverity(string stage, string severity, string rule)
    {
        var body = Envelope(stage, severity);
        var finding = OpsExternalEventMapper.Map(body);
        finding.Should().NotBeNull();
        finding!.Rule.Should().Be(rule);
        finding.Severity.ToString().Should().Be(severity);
        finding.Title.Should().NotBeNullOrWhiteSpace();
        finding.Explanation.Should().Be("The outside watchdog checked the site.");
        finding.Subject.OperationId.Should().Be(stage == "observed" ? null : "a89342df-c9cf-45dd-ae83-118a94825f71");
        finding.RecommendedAction.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("schemaVersion", "2")]
    [InlineData("schemaVersion", "\"1\"")]
    [InlineData("stage", "\"action:delete_database\"")]
    [InlineData("stage", "\"diagnosed:unknown\"")]
    [InlineData("severity", "\"Emergency\"")]
    [InlineData("incidentId", "\"invalid\"")]
    [InlineData("message", "\"\"")]
    [InlineData("stackName", "null")]
    [InlineData("availability", "\"Unknown\"")]
    [InlineData("action", "\"delete_database\"")]
    [InlineData("recovery", "{\"durationSeconds\":-1,\"lastAction\":null}")]
    [InlineData("recovery", "{\"durationSeconds\":10,\"lastAction\":{}}")]
    [InlineData("recovery", "false")]
    [Operation(Operations.TestInfrastructure)]
    public void MalformedWatchdog_IsRejectedAtIngestion(string property, string value)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(Envelope("recovered", "Info"))!;
        root["detail"]![property] = System.Text.Json.Nodes.JsonNode.Parse(value);
        var parse = () => OpsExternalEventMapper.Parse(root.ToJsonString());
        parse.Should().Throw<JsonException>();
        OpsExternalEventMapper.Map(OpsExternalEventTests.Envelope("aws.health", "AWS Health Event", "{}"))
            .Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void UnknownWatchdogType_IsRejected()
    {
        var parse = () => OpsExternalEventMapper.Parse(Envelope("observed", "Info")
            .Replace("Honua watchdog observation", "Unknown watchdog type", StringComparison.Ordinal));
        parse.Should().Throw<JsonException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void EqualTimestampRecovery_RetiresEarlierIncidentStagesRegardlessOfDeliveryOrder()
    {
        var stages = new[] { "recovered", "needs_person", "action:requested", "diagnosed:server_wedged", "probe_blocked" };
        var events = stages.Select((stage, index) => OpsExternalEventMapper.Parse(Envelope(stage, "Warning")
            .Replace("7a92fa24", $"7a92fa2{index}", StringComparison.Ordinal))).ToArray();
        var now = DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture);
        var findings = OpsExternalEventMapper.MapRecent(events, now);
        findings.Should().ContainSingle().Which.Rule.Should().Be("watchdog-recovered");
        OpsExternalEventMapper.MapRecent(events.Reverse().ToArray(), now).Select(f => f.Id)
            .Should().Equal(findings.Select(f => f.Id));
    }

    [UnitTheory]
    [InlineData("probe_blocked", "diagnosed:server_wedged", "watchdog-diagnosed")]
    [InlineData("diagnosed:server_wedged", "action:requested", "watchdog-action")]
    [InlineData("action:requested", "needs_person", "watchdog-needs-person")]
    [InlineData("needs_person", "recovered", "watchdog-recovered")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_EqualTimestamp_PreservesCausalStageOrder(string earlier, string later, string rule)
    {
        var first = OpsExternalEventMapper.Parse(Envelope(earlier, "Warning"));
        var second = OpsExternalEventMapper.Parse(Envelope(later, "Warning")
            .Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal));
        var now = DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture);
        OpsExternalEventMapper.MapRecent([second, first], now).Should().ContainSingle().Which.Rule.Should().Be(rule);
        OpsExternalEventMapper.MapRecent([first, second], now).Should().ContainSingle().Which.Rule.Should().Be(rule);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void DistinctIncidents_AreNotCollapsedAndDuplicateDeliveryKeepsOneFinding()
    {
        var first = OpsExternalEventMapper.Parse(Envelope("recovered", "Info"));
        var second = OpsExternalEventMapper.Parse(first.Body.Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal)
            .Replace("a89342df", "b89342df", StringComparison.Ordinal));
        OpsExternalEventMapper.MapRecent([first, second, first], DateTimeOffset.UtcNow).Should().HaveCount(2);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void UnsupportedStoredWatchdog_DoesNotHideOtherFindings()
    {
        var aws = OpsExternalEventMapper.Parse(OpsExternalEventTests.Envelope("aws.health", "AWS Health Event", "{}"));
        var unknown = new OpsExternalEvent("old-watchdog", aws.OccurredAt,
            Envelope("recovered", "Info").Replace("schemaVersion\":1", "schemaVersion\":2", StringComparison.Ordinal));
        OpsExternalEventMapper.MapRecent([unknown, aws], DateTimeOffset.UtcNow)
            .Should().ContainSingle().Which.Rule.Should().Be("aws-health-event");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecoveryWithRecordedAction_PreservesProducerExplanation()
    {
        var body = Envelope("recovered", "Info").Replace("\"recovery\":null",
            "\"recovery\":{\"durationSeconds\":120,\"lastAction\":{\"type\":\"restart\",\"at\":1794614400,\"outcome\":\"unknown\"}}", StringComparison.Ordinal);
        OpsExternalEventMapper.Parse(body);
        OpsExternalEventMapper.Map(body)!.Explanation.Should().Be("The outside watchdog checked the site.");
    }

    internal static string Envelope(string stage, string severity)
    {
        var type = stage == "observed" ? "Honua watchdog observation" : "Honua watchdog incident";
        var incident = stage == "observed" ? "" : "\"incidentId\":\"a89342df-c9cf-45dd-ae83-118a94825f71\",";
        var detail = $$$"""{"schemaVersion":1,"stackName":"stack",{{{incident}}}"stage":"{{{stage}}}","severity":"{{{severity}}}","diagnosis":"server_wedged","action":null,"message":"The outside watchdog checked the site.","availability":"Standard","recovery":null,"facts":{}} """;
        return OpsExternalEventTests.Envelope("honua.watchdog", type, detail);
    }
}
