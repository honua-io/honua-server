// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using static Honua.Server.Tests.Features.Infrastructure.Monitoring.OpsExternalEventResourceConditionTests;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsFailoverFindingsTests
{
    private const string Database = "arn:aws:rds:eu-north-1:123456789012:db:honua";

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_Failover_IsOneFindingWithoutTheRestartWhateverTheOrderOfDelivery()
    {
        var started = DatabaseEvent(0, "failover", "Multi-AZ instance failover started.");
        var restarted = DatabaseEvent(0.5, "availability", "DB instance restarted");
        var completed = DatabaseEvent(1, "failover", "Multi-AZ instance failover completed");

        var onlyStarted = Findings(Start.AddMinutes(1), started).Should().ContainSingle().Subject;
        var whole = Findings(Start.AddMinutes(5), started, restarted, completed).Should().ContainSingle().Subject;
        var reversed = Findings(Start.AddMinutes(5), completed, restarted, started).Should().ContainSingle().Subject;

        whole.Rule.Should().Be("rds-failover");
        whole.Severity.Should().Be(OpsFindingSeverity.Warning);
        whole.Explanation.Should().Contain("failover started; DB instance restarted; Multi-AZ instance failover completed").And.Contain("no action is needed");
        whole.DetectedAt.Should().Be(Start);
        new[] { onlyStarted.Id, reversed.Id }.Should().OnlyContain(id => id == whole.Id);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_SecondFailoverHoursLater_IsANewFindingBesideTheFirst()
    {
        var first = DatabaseEvent(0, "failover", "Multi-AZ instance failover completed");
        var second = DatabaseEvent(360, "failover", "Multi-AZ instance failover completed");

        var both = Findings(Start.AddHours(7), first, second);

        both.Should().HaveCount(2).And.OnlyHaveUniqueItems(static finding => finding.Id);
        both.Select(static finding => finding.Id).Should().Contain(Findings(Start.AddHours(1), first).Single().Id);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_RestartHoursAfterAFailover_IsItsOwnFinding()
        => Findings(Start.AddHours(4), DatabaseEvent(0, "failover", "completed"), DatabaseEvent(180, "availability", "DB instance restarted"))
            .Select(static finding => finding.Rule).Should().BeEquivalentTo("rds-failover", "rds-availability");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ServingResourceErrors_FromAnUnreachableDatabase_AreBriefOnlyForTheLengthOfAFailover()
    {
        var tracker = new ServingResourceErrorTracker();
        var path = new PathString("/rest/services/roads/FeatureServer/2/query");

        tracker.Record(path, new(StatusCodes.Status503ServiceUnavailable) { DatabaseUnreachable = true }, Start);
        tracker.Record(path, new(StatusCodes.Status500InternalServerError), Start.AddMinutes(1));
        var duringFailover = tracker.ReadSnapshots(Start.AddMinutes(1)).Should().ContainSingle().Subject;
        tracker.Record(path, new(StatusCodes.Status503ServiceUnavailable) { DatabaseUnreachable = true }, Start.AddMinutes(3));
        tracker.Record(path, new(StatusCodes.Status503ServiceUnavailable) { DatabaseUnreachable = true }, Start.AddMinutes(6));
        var longOutage = tracker.ReadSnapshots(Start.AddMinutes(6)).Should().ContainSingle().Subject;

        var rarelyAsked = new ServingResourceErrorTracker();
        rarelyAsked.Record(path, new(StatusCodes.Status503ServiceUnavailable) { DatabaseUnreachable = true }, Start);
        rarelyAsked.Record(path, new(StatusCodes.Status503ServiceUnavailable) { DatabaseUnreachable = true }, Start.AddMinutes(4));
        rarelyAsked.ReadSnapshots(Start.AddMinutes(4)).Should().ContainSingle().Which.DatabaseOutageIsBrief.Should().BeFalse("no request succeeded in between");

        duringFailover.DatabaseOutageIsBrief.Should().BeTrue();
        duringFailover.WithoutDatabaseOutage().ServerErrorCount.Should().Be(1);
        longOutage.DatabaseOutageIsBrief.Should().BeFalse("a database that stays away is reported per layer");
    }

    private static EventReport DatabaseEvent(double minute, string category, string message)
        => Report("aws.rds", "RDS DB Instance Event", $$"""{"EventCategories":["{{category}}"],"Message":"{{message}}"}""") with
        { Resource = Database, After = TimeSpan.FromMinutes(minute) };
}
