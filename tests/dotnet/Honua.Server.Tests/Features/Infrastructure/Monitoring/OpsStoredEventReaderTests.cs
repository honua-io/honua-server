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
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsStoredEventReaderTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.Parse("2026-11-14T00:00:05Z", CultureInfo.InvariantCulture);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Alarm_KeepsItsNameAndFinding_AndDropsTheAccountNumber()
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
        item.FindingId.Should().NotBeNullOrWhiteSpace();
        item.FindingTitle.Should().NotContain("123456789012");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void DeploymentThatLeadsToNoFinding_IsStillListed()
    {
        var item = Map(
            "aws.ecs", "ECS Deployment State Change", """{"eventName":"SERVICE_DEPLOYMENT_IN_PROGRESS","deploymentId":"ecs-svc/42"}""");

        item.Deployment.Should().Be("ecs-svc/42");
        item.FindingId.Should().BeNull();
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
        new OpsStoredEvent(OpsExternalEventMapper.Parse(OpsExternalEventTests.Envelope(source, kind, detail)), Received));

    private static ServiceProvider Services(IOpsExternalEventStore store) =>
        new ServiceCollection().AddSingleton(store).BuildServiceProvider();

    private static OpsStoredEventReader Reader(IServiceProvider services) => new(services, TimeProvider.System);
}
