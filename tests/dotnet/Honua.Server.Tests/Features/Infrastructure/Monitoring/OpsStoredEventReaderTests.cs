// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Honua.Server.Tests.Features.Infrastructure.Monitoring.OpsExternalEventResourceConditionTests;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsStoredEventReaderTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.Parse("2026-11-14T00:00:05Z", CultureInfo.InvariantCulture);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Alarm_KeepsItsNameAndTitle_AndDropsTheAccountNumber()
    {
        var item = Map(
            "aws.cloudwatch",
            "CloudWatch Alarm State Change",
            """{"alarmName":"stack-errors-123456789012","state":{"value":"ALARM","reason":"seen in 123456789012"}}""");

        item.Kind.Should().Be("CloudWatch Alarm State Change");
        item.Source.Should().Be("aws.cloudwatch");
        item.Alarm.Should().Be("stack-errors-[account]");
        item.Resource.Should().Be("service/stack/server");
        item.OccurredAt.Should().Be(DateTimeOffset.Parse("2026-11-14T00:00:00Z", CultureInfo.InvariantCulture));
        item.ReceivedAt.Should().Be(Received);
        item.FindingTitle.Should().NotBeNullOrWhiteSpace().And.NotContain("123456789012");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task DeploymentThatLeadsToNoFinding_IsStillListed()
    {
        EventReport[] reports =
            [Report("aws.ecs", "ECS Deployment State Change", """{"eventName":"SERVICE_DEPLOYMENT_IN_PROGRESS","deploymentId":"ecs-svc/42"}""")];

        var item = (await ListAsync(Start.AddMinutes(1), reports)).Should().ContainSingle().Subject;

        item.Deployment.Should().Be("ecs-svc/42");
        item.FindingId.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("cannot start")]
    [InlineData("unhealthy")]
    [InlineData("alarm")]
    [Operation(Operations.TestInfrastructure)]
    public async Task EventsOfAFailedRelease_NameTheOneFindingThatTheInboxShows(string cause)
    {
        var (now, reports) = (Start.AddMinutes(25), OpsReleaseFindingsTests.UndoneRelease(cause));

        var items = await ListAsync(now, reports);

        var shown = Findings(now, reports).Should().ContainSingle().Subject;
        var named = items.Where(static item => item.FindingId is not null).ToArray();
        named.Should().OnlyContain(item => item.FindingId == shown.Id && item.FindingTitle == shown.Title);
        named.Select(static item => $"aws-event:{item.Id}").Should().BeEquivalentTo(shown.EvidenceRefs);
    }

    public static TheoryData<string> IncidentsWithTwoReports => new() { "health event", "watchdog incident", "failover" };

    [UnitTheory]
    [MemberData(nameof(IncidentsWithTwoReports))]
    [Operation(Operations.TestInfrastructure)]
    public async Task EveryReportOfAnOpenIncident_NamesItsFinding(string incident)
    {
        var (now, reports) = (Start.AddMinutes(10), TwoReports(incident));

        var items = await ListAsync(now, reports);

        var shown = Findings(now, reports).Should().ContainSingle().Subject;
        items.Should().HaveCount(2).And.OnlyContain(item => item.FindingId == shown.Id && item.FindingTitle == shown.Title);
    }

    private static EventReport[] TwoReports(string incident) => incident switch
    {
        "health event" => Twice(static step => Report("aws.health", "AWS Health Event",
            $$"""{"eventArn":"arn:aws:health:global::event/one","statusCode":"open","page":"{{step}}"}""")),
        "watchdog incident" => Twice(static step => Report("honua.watchdog", "Honua watchdog incident",
            $$"""{"schemaVersion":1,"incidentId":"18425bb2-1777-4560-b17f-5e24dcb4d176","stage":"{{(step == 1 ? "observed" : "needs_person")}}","severity":"Critical","message":"The server does not answer."}""")),
        _ => Twice(static step => Report("aws.rds", "RDS DB Instance Event",
            $$"""{"EventCategories":["{{(step == 1 ? "failover" : "availability")}}"],"Message":"step {{step}}"}""")),
    };

    private static EventReport[] Twice(Func<int, EventReport> report)
        => [report(1), report(2) with { After = TimeSpan.FromMinutes(2) }];

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReportOfAProblemThatEnded_DoesNotNameTheFindingOfItsReturn()
    {
        var low = Report("aws.rds", "RDS DB Instance Event", """{"EventCategories":["low storage"]}""");
        var extended = low with { Detail = """{"EventCategories":["configuration change"],"EventID":"RDS-EVENT-0218"}""", After = TimeSpan.FromHours(1) };
        EventReport[] reports = [low, extended, low with { After = TimeSpan.FromHours(2) }];

        var items = await ListAsync(Start.AddHours(3), reports);

        var shown = Findings(Start.AddHours(3), reports).Should().ContainSingle().Subject;
        items.Select(static item => item.FindingId).Should().Equal(null, null, shown.Id);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EventOfAnAlarm_NamesItsFindingOnlyWhileTheAlarmIsOpen()
    {
        EventReport[] reports = [OpsReleaseFindingsTests.ServingAlarm(0, "ALARM"), OpsReleaseFindingsTests.ServingAlarm(5, "OK")];

        var whileOpen = await ListAsync(Start.AddMinutes(4), reports[..1]);
        var items = await ListAsync(Start.AddMinutes(10), reports);

        whileOpen.Should().ContainSingle().Which.FindingId
            .Should().Be(Findings(Start.AddMinutes(4), reports[0]).Should().ContainSingle().Subject.Id);
        Findings(Start.AddMinutes(10), reports).Should().BeEmpty();
        items.Should().HaveCount(2).And.OnlyContain(item => item.FindingId == null);
        items[0].FindingTitle.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTheory]
    [InlineData("not-a-cursor")]
    [InlineData(".event")]
    [InlineData("12.")]
    [InlineData("9223372036854775807.event")]
    [Operation(Operations.TestInfrastructure)]
    public async Task UnknownCursor_IsRefused(string cursor)
    {
        await using var services = Services(Substitute.For<IOpsExternalEventStore>());

        var list = () => Reader(services).ListAsync(new OpsStoredEventFilter { Cursor = cursor }, CancellationToken.None);

        await list.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(201)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PageSizeOutsideTheLimits_IsRefused(int pageSize)
    {
        await using var services = Services(Substitute.For<IOpsExternalEventStore>());

        var list = () => Reader(services).ListAsync(new OpsStoredEventFilter { PageSize = pageSize }, CancellationToken.None);

        await list.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task FromLaterThanTo_IsRefused()
    {
        await using var services = Services(Substitute.For<IOpsExternalEventStore>());

        var list = () => Reader(services).ListAsync(
            new OpsStoredEventFilter { From = Received, To = Received.AddMinutes(-1) }, CancellationToken.None);

        await list.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ServerWithoutAnEventStore_SaysSo()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();

        var list = () => Reader(services).ListAsync(new OpsStoredEventFilter(), CancellationToken.None);

        await list.Should().ThrowAsync<GeoprocessingPreconditionFailedException>().WithMessage("*PostgreSQL*");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EmptyList_WithAnEventQueue_SaysThatTheServerReceivesEvents()
    {
        await using var services = StoreWithoutEvents().AddSingleton(Substitute.For<IOpsEventQueueClient>()).BuildServiceProvider();

        var answer = await Reader(services).ListAsync(new OpsStoredEventFilter(), CancellationToken.None);

        answer.Items.Should().BeEmpty();
        answer.HasMore.Should().BeFalse();
        answer.Collecting.Should().BeTrue();
        answer.RetentionDays.Should().Be(OpsStoredEvent.RetentionDays);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EmptyList_WithoutAnEventQueue_SaysThatTheServerReceivesNone()
    {
        await using var services = StoreWithoutEvents().BuildServiceProvider();

        var answer = await Reader(services).ListAsync(new OpsStoredEventFilter(), CancellationToken.None);

        answer.Items.Should().BeEmpty();
        answer.Collecting.Should().BeFalse();
    }

    private static IServiceCollection StoreWithoutEvents()
    {
        var store = Substitute.For<IOpsExternalEventStore>();
        store.ListStoredAsync(Arg.Any<OpsStoredEventQuery>(), Arg.Any<CancellationToken>()).Returns(new OpsStoredEventPage([], null));
        return new ServiceCollection().AddSingleton(store);
    }

    private static OpsStoredEventResponse Map(string source, string kind, string detail) => OpsStoredEventMapper.Map(
        new OpsStoredEvent(OpsExternalEventMapper.Parse(OpsExternalEventTests.Envelope(source, kind, detail)), Received), OpsShownFindings.None);

    private static async Task<IReadOnlyList<OpsStoredEventResponse>> ListAsync(DateTimeOffset now, EventReport[] reports)
    {
        var events = EventsOf(reports);
        var store = Substitute.For<IOpsExternalEventStore>();
        store.ReadRecentAsync(Arg.Any<OpsExternalEventQuery>(), Arg.Any<CancellationToken>()).Returns(events);
        store.ReadUnchangedConditionsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ListStoredAsync(Arg.Any<OpsStoredEventQuery>(), Arg.Any<CancellationToken>())
            .Returns(new OpsStoredEventPage([.. events.Select(static stored => new OpsStoredEvent(stored, Received))], null));
        await using var services = Services(store);

        var answer = await new OpsStoredEventReader(services, new ManualTimeProvider(now))
            .ListAsync(new OpsStoredEventFilter(), CancellationToken.None);
        return answer.Items;
    }

    private static ServiceProvider Services(IOpsExternalEventStore store) =>
        new ServiceCollection().AddSingleton(store).BuildServiceProvider();

    private static OpsStoredEventReader Reader(IServiceProvider services) => new(services, TimeProvider.System);
}
