// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Observability;

public sealed class AuditDetailsProjectionTests
{
    [UnitTest]
    public void Project_AutonomyPolicyChange_ExposesCurrentMode()
    {
        var previous = new OpsAutonomyPolicy { Rule = "alert-dispatch-backlog", Mode = OpsAutonomyMode.ProposeOnly };
        var current = new OpsAutonomyPolicy { Rule = "alert-dispatch-backlog", Mode = OpsAutonomyMode.AutoApply };
        var record = new AuditEventRecord
        {
            AuditId = 10,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.ConfigChange,
            Actor = "admin",
            ActorType = AuditActorType.UserId,
            ResourceType = "ops_autonomy_policy",
            ResourceId = current.Rule,
            Action = "ops.autonomy.policy_changed",
            Outcome = AuditOutcome.Success,
            CorrelationId = current.Rule,
            Details = PostgresOpsAutonomyPolicyStore.BuildPolicyAuditDetails(previous, current, "promote"),
        };

        var projected = AuditDetailsProjection.Project(record);
        projected.Should().NotBeNullOrWhiteSpace();
        using var document = JsonDocument.Parse(projected!);
        document.RootElement.GetProperty("rule").GetString().Should().Be(current.Rule);
        document.RootElement.GetProperty("mode").GetString().Should().Be("AutoApply");
    }

    [UnitTest]
    public void Project_AutonomySettingsChange_ExposesCurrentKillSwitchValue()
    {
        var previous = new OpsAutonomySettings { KillSwitchEnabled = false };
        var current = new OpsAutonomySettings { KillSwitchEnabled = true };
        var record = new AuditEventRecord
        {
            AuditId = 11,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.ConfigChange,
            Actor = "admin",
            ActorType = AuditActorType.UserId,
            ResourceType = "ops_autonomy_policy",
            ResourceId = "default",
            Action = "ops.autonomy.policy_changed",
            Outcome = AuditOutcome.Success,
            CorrelationId = "default",
            Details = PostgresOpsAutonomyPolicyStore.BuildSettingsAuditDetails(previous, current, "stop"),
        };

        var projected = AuditDetailsProjection.Project(record);
        projected.Should().NotBeNullOrWhiteSpace();
        using var document = JsonDocument.Parse(projected!);
        document.RootElement.GetProperty("killSwitchEnabled").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public void Project_TopLevelModeAndKillSwitch_TakePrecedenceOverNestedCurrent()
    {
        var record = new AuditEventRecord
        {
            AuditId = 12,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.ConfigChange,
            Actor = "admin",
            ActorType = AuditActorType.UserId,
            ResourceType = "ops_autonomy_policy",
            ResourceId = "rule-a",
            Action = "ops.autonomy.policy_changed",
            Outcome = AuditOutcome.Success,
            CorrelationId = "rule-a",
            Details = """{"rule":"rule-a","mode":"AutoApply","killSwitchEnabled":false,"current":{"mode":"ProposeOnly","killSwitchEnabled":true}}""",
        };

        var projected = AuditDetailsProjection.Project(record);
        projected.Should().NotBeNullOrWhiteSpace();
        using var document = JsonDocument.Parse(projected!);
        document.RootElement.GetProperty("mode").GetString().Should().Be("AutoApply");
        document.RootElement.GetProperty("killSwitchEnabled").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    public void Project_AutonomyPolicyChangeWithControlCharactersInReason_RemainsParsable()
    {
        const string reason = "line1\nline2\t\"quoted\"\r\n\u0001ctrl";
        var record = new AuditEventRecord
        {
            AuditId = 13,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.ConfigChange,
            Actor = "admin",
            ActorType = AuditActorType.UserId,
            ResourceType = "ops_autonomy_policy",
            ResourceId = "alert-dispatch-backlog",
            Action = "ops.autonomy.policy_changed",
            Outcome = AuditOutcome.Success,
            CorrelationId = "alert-dispatch-backlog",
            Details = PostgresOpsAutonomyPolicyStore.BuildPolicyAuditDetails(
                new OpsAutonomyPolicy { Rule = "alert-dispatch-backlog", Mode = OpsAutonomyMode.ProposeOnly },
                new OpsAutonomyPolicy { Rule = "alert-dispatch-backlog", Mode = OpsAutonomyMode.AutoApply },
                reason),
        };

        var projected = AuditDetailsProjection.Project(record);
        projected.Should().NotBeNullOrWhiteSpace();
        using var document = JsonDocument.Parse(projected!);
        document.RootElement.GetProperty("rule").GetString().Should().Be("alert-dispatch-backlog");
        document.RootElement.GetProperty("mode").GetString().Should().Be("AutoApply");
    }

    [UnitTest]
    public void Project_AutonomySettingsChangeWithControlCharactersInReason_RemainsParsable()
    {
        const string reason = "stop\nwith\ttab\r\n\u0002ctrl";
        var record = new AuditEventRecord
        {
            AuditId = 14,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.ConfigChange,
            Actor = "admin",
            ActorType = AuditActorType.UserId,
            ResourceType = "ops_autonomy_policy",
            ResourceId = "global",
            Action = "ops.autonomy.policy_changed",
            Outcome = AuditOutcome.Success,
            CorrelationId = "global",
            Details = PostgresOpsAutonomyPolicyStore.BuildSettingsAuditDetails(
                new OpsAutonomySettings { KillSwitchEnabled = false },
                new OpsAutonomySettings { KillSwitchEnabled = true },
                reason),
        };

        var projected = AuditDetailsProjection.Project(record);
        projected.Should().NotBeNullOrWhiteSpace();
        using var document = JsonDocument.Parse(projected!);
        document.RootElement.GetProperty("killSwitchEnabled").GetBoolean().Should().BeTrue();
    }
}
