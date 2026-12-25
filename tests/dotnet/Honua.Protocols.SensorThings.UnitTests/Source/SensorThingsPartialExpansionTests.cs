// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.SensorThings;
using Honua.Protocols.SensorThings.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsPartialExpansionTests
{
    private const string StationsWithLatestObservations =
        "$expand=Things($top=100;$expand=Datastreams($top=10;$expand=Observations($top=100)))";

    [UnitTest]
    public async Task BusyStations_GiveAShorterPageOfWholeStations()
    {
        var store = new GeneratedStore { ["Things"] = 1, ["Datastreams"] = 2, ["Observations"] = 100 };

        var page = await ReadAsync(store, "/sta/v1.1/Locations", "?$top=200&" + StationsWithLatestObservations);

        var stations = page["value"]!.AsArray();
        stations.Should().HaveCount(9, "each station needs 1 Thing, 2 Datastreams and 200 Observations");
        Collections(page, "Observations").Should().HaveCount(18).And.OnlyContain(static observations => observations.Count == 100);
        Links(page, "Observations").Should().BeEmpty("the store holds no more Observations than were asked for");
        page["@iot.nextLink"]!.GetValue<string>().Should().Contain("&$skip=9");
    }

    [UnitTest]
    public async Task StationsWithManyDatastreams_StillGiveTheirObservations()
    {
        var store = new GeneratedStore { ["Things"] = 1, ["Datastreams"] = 10, ["Observations"] = 100 };

        var page = await ReadAsync(store, "/sta/v1.1/Locations", "?$top=200&" + StationsWithLatestObservations);

        page["value"]!.AsArray().Should().ContainSingle();
        Collections(page, "Observations").Should().HaveCount(10).And.OnlyContain(static observations => observations.Count == 100);
        store.RowsRead.Should().BeLessThanOrEqualTo(201 + SensorThingsEndpoints.MaxExpansionRows + 200 + 200 + 2000 + 3);
    }

    [UnitTest]
    public async Task OneStationThatIsTooLarge_IsCutInsideWithLinks()
    {
        var store = new GeneratedStore { ["Datastreams"] = 30, ["Observations"] = 100 };

        var page = await ReadAsync(store, "/sta/v1.1/Things", "?$top=5&$expand=Datastreams($expand=Observations)");

        var datastreams = Collections(page, "Datastreams").Should().ContainSingle().Subject;
        datastreams.Should().HaveCount(30);
        Collections(page, "Observations").Sum(static observations => observations.Count).Should().Be(1970);
        Links(page, "Observations").Should().HaveCount(11);
        datastreams[19]!["Observations@iot.nextLink"]!.GetValue<string>().Should().Contain("&$skip=70");
        datastreams[29]!["Observations@iot.nextLink"]!.GetValue<string>().Should().Contain("&$skip=0");
        page["@iot.nextLink"]!.GetValue<string>().Should().Contain("&$skip=1");
    }

    [UnitTest]
    public async Task SingleRelatedEntities_AreNeverLeftOut()
    {
        var store = new GeneratedStore { ["Thing"] = 1, ["Sensor"] = 1, ["ObservedProperty"] = 1, ["Observations"] = 101, ["FeatureOfInterest"] = 1 };

        var page = await ReadAsync(
            store, "/sta/v1.1/Datastreams", "?$top=1000&$expand=Observations($expand=FeatureOfInterest),Thing,Sensor,ObservedProperty");

        var datastreams = page["value"]!.AsArray();
        datastreams.Should().HaveCount(9, "each needs 3 single entities and 100 Observations with their feature")
            .And.OnlyContain(static datastream => datastream!["Thing"] != null && datastream["Sensor"] != null && datastream["ObservedProperty"] != null);
        Collections(page, "Observations").SelectMany(static observations => observations)
            .Should().HaveCount(900).And.OnlyContain(static observation => observation!["FeatureOfInterest"] != null);
    }

    [UnitTest]
    public async Task SingleRelatedEntitiesAlone_ShortenThePage()
    {
        var store = new GeneratedStore { ["Thing"] = 1, ["Sensor"] = 1, ["ObservedProperty"] = 1 };

        var page = await ReadAsync(store, "/sta/v1.1/Datastreams", "?$top=1000&$expand=Thing,Sensor,ObservedProperty");

        page["value"]!.AsArray().Should().HaveCount(666);
        page["@iot.nextLink"]!.GetValue<string>().Should().Contain("&$skip=666");
    }

    [UnitTest]
    public async Task ExpansionThatFits_ReturnsTheWholePage()
    {
        var store = new GeneratedStore { ["Datastreams"] = 3 };

        var page = await ReadAsync(store, "/sta/v1.1/Things", "?$top=100&$expand=Datastreams");

        page["value"]!.AsArray().Should().HaveCount(100);
        Links(page, "Datastreams").Should().BeEmpty();
    }

    private static IEnumerable<JsonArray> Collections(JsonNode? node, string navigation) => Members(node, navigation).OfType<JsonArray>();

    private static IEnumerable<JsonNode?> Links(JsonNode? node, string navigation) => Members(node, navigation + "@iot.nextLink");

    private static IEnumerable<JsonNode?> Members(JsonNode? node, string name) => node switch
    {
        JsonObject entity => entity.SelectMany(member => (member.Key == name ? [member.Value] : Array.Empty<JsonNode?>()).Concat(Members(member.Value, name))),
        JsonArray entities => entities.SelectMany(entity => Members(entity, name)),
        _ => []
    };

    private static async Task<JsonObject> ReadAsync(GeneratedStore store, string path, string query)
    {
        var result = await SensorThingsEndpoints.HandleCoreRead(
            Context(path, query), store.AsEntityStore(), new StaFilterTranslator(Substitute.For<IFilterExpressionService>()));

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        return result.Should().BeAssignableTo<IValueHttpResult>().Subject.Value.Should().BeOfType<JsonObject>().Subject;
    }

    private static DefaultHttpContext Context(string path, string query)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("default");
        tenant.Source.Returns(TenantContextSource.Default);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "sensor-reader")], "Test")),
            RequestServices = new ServiceCollection()
                .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
                .AddSingleton(tenant)
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                .BuildServiceProvider()
        };
        context.Request.Path = path;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("sensor.example.test");
        context.Request.QueryString = new QueryString(query);
        return context;
    }

    // Every parent has the same number of related entities per navigation, and rows are read as the
    // PostgreSQL store reads them: in parent order, up to the limit.
    private sealed class GeneratedStore : Dictionary<string, int>
    {
        private const int PageEntities = 5000;

        public int RowsRead { get; private set; }

        public ISensorThingsEntityStore AsEntityStore()
        {
            var store = Substitute.For<ISensorThingsEntityStore>();
            store.QueryEntitiesAsync(Arg.Any<string>(), Arg.Any<SensorThingsEntityQuery>(), Arg.Any<CancellationToken>())
                .Returns(call => ReadPage(call.Arg<SensorThingsEntityQuery>()));
            store.QueryExpandedEntitiesAsync(Arg.Any<string>(), Arg.Any<SensorThingsExpandedEntityQuery>(), Arg.Any<CancellationToken>())
                .Returns(call => ReadExpandedPages(call.Arg<SensorThingsExpandedEntityQuery>()));
            return store;
        }

        private SensorThingsEntityPage ReadPage(SensorThingsEntityQuery query)
        {
            var available = query.Navigation is { } navigation ? this.GetValueOrDefault(navigation) : PageEntities;
            var rows = Enumerable.Range(query.Skip, Math.Clamp(available - query.Skip, 0, query.Top))
                .Select(index => JsonSerializer.SerializeToElement(new Dictionary<string, long> { ["@iot.id"] = ((query.ParentId ?? 0) * 100) + index + 1 }))
                .ToArray();
            RowsRead += rows.Length;
            return new SensorThingsEntityPage(rows, available);
        }

        private Dictionary<long, SensorThingsEntityPage> ReadExpandedPages(SensorThingsExpandedEntityQuery query)
        {
            var pages = new Dictionary<long, SensorThingsEntityPage>();
            var limit = query.MaxTotalEntities is { } maximum ? maximum <= 0 ? 1 : maximum + query.ParentIds.Count + 1 : int.MaxValue;
            foreach (var parent in query.ParentIds)
            {
                var page = ReadPage(new(null, [], query.OrderBySql, query.Skip, Math.Min(query.Top, limit),
                    query.ParentSet, parent, query.Navigation));
                pages[parent] = page with { IsRead = limit > 0 };
                limit -= page.Entities.Count;
            }

            return pages;
        }
    }
}
