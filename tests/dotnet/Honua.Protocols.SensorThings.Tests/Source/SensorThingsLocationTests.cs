// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Features.Protocols.SensorThings.SensorThingsTestData;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsLocationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // OGC 18-088 8.2.2 and 8.2.3: a Thing's Location is its last known one, and a new Location adds a
    // HistoricalLocation.
    [IntegrationTheory]
    [InlineData("Locations", "B")]
    [InlineData("Things({0})/Locations", "B")]
    [InlineData("Locations", "A,B")]
    [InlineData("Things({0})/Locations", "A,B")]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Things({id})/Locations")]
    [Endpoint("POST /sta/v1.1/Locations")]
    public async Task CreateLocation_ForAThing_BecomesItsCurrentLocation(string path, string visited)
    {
        var thing = await CreateThingAsync(visited == "A,B" ? [PointLocation("A", 8.40, 49.00)] : []);
        var next = PointLocation("B", 8.42, 49.02);
        if (path == "Locations")
        {
            next["Things"] = new JsonArray(Reference(thing));
        }

        await CreateAsync(_fixture, string.Format(CultureInfo.InvariantCulture, path, thing), next);

        (await ReadNamesAsync(_fixture, $"Things({thing})/Locations")).Should().Equal("B");
        var history = (await ReadAsync(_fixture, $"Things({thing})/HistoricalLocations?$orderby=time&$expand=Locations"))["value"]!.AsArray();
        history.Select(static entry => entry!["Locations"]!.AsArray().Single()!["name"]!.GetValue<string>())
            .Should().Equal(visited.Split(','));
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Things({id})/Locations")]
    public async Task CreateLocation_InAnotherEncoding_AlsoReplacesTheEarlierPlace()
    {
        var thing = await CreateThingAsync([PointLocation("A", 8.40, 49.00)]);

        await CreateAsync(_fixture, $"Things({thing})/Locations", InTestEncoding("Room 12"));

        (await ReadNamesAsync(_fixture, $"Things({thing})/Locations")).Should().Equal("Room 12");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Locations")]
    public async Task CreateLocation_WithANewThing_KeepsTheLocationsSentWithThatThing()
    {
        var body = PointLocation("Outside", 8.40, 49.00);
        body["Things"] = new JsonArray(new JsonObject
        {
            ["name"] = "Two representations",
            ["description"] = "Synthetic",
            ["Locations"] = new JsonArray(InTestEncoding("Room 12"))
        });

        var location = await CreateAsync(_fixture, "Locations", body);

        var thing = Id((await ReadAsync(_fixture, $"Locations({location})/Things"))["value"]!.AsArray().Single()!);
        (await ReadNamesAsync(_fixture, $"Things({thing})/Locations")).Should().BeEquivalentTo("Outside", "Room 12");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Things")]
    public async Task CreateThing_WithTwoLocationsInOneEncoding_IsRefused()
    {
        var things = await CountAsync(_fixture, "Things");

        var (status, body) = await SendAsync(
            _fixture, (HttpMethod.Post, "Things"), Thing([PointLocation("A", 8.40, 49.00), PointLocation("B", 8.42, 49.02)]));

        status.Should().Be(HttpStatusCode.BadRequest, body);
        (await CountAsync(_fixture, "Things")).Should().Be(things);
    }

    // OGC 18-088 8.2.1, Table 4: a Thing's Locations are representations of one place in different encodings.
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/HistoricalLocations")]
    public async Task CreateHistoricalLocation_WithTwoRepresentationsForTheThing_MakesBothCurrent()
    {
        var thing = await CreateThingAsync([PointLocation("A", 8.40, 49.00)]);

        await CreateAsync(_fixture, "HistoricalLocations", EarlierVisit(thing, [PointLocation("B", 8.42, 49.02), InTestEncoding("Room 12")]));

        (await ReadNamesAsync(_fixture, $"Things({thing})/Locations")).Should().BeEquivalentTo("B", "Room 12");
        var history = (await ReadAsync(_fixture, $"Things({thing})/HistoricalLocations?$orderby=time&$expand=Locations"))["value"]!.AsArray();
        history.Select(static entry => string.Join('+', entry!["Locations"]!.AsArray().Select(static location => location!["name"]!.GetValue<string>()).Order()))
            .Should().Equal("B+Room 12", "A", "B+Room 12");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/HistoricalLocations")]
    public async Task CreateHistoricalLocation_WithTwoPlacesForTheThing_IsRefused()
    {
        var thing = await CreateThingAsync([PointLocation("A", 8.40, 49.00)]);
        var locations = await CountAsync(_fixture, "Locations");

        var (status, body) = await SendAsync(_fixture, (HttpMethod.Post, "HistoricalLocations"),
            EarlierVisit(thing, [PointLocation("B", 8.42, 49.02), PointLocation("C", 8.44, 49.04)]));

        status.Should().Be(HttpStatusCode.BadRequest, body);
        (await ReadNamesAsync(_fixture, $"Things({thing})/Locations")).Should().Equal("A");
        (await CountAsync(_fixture, "Locations")).Should().Be(locations);
    }

    private Task<long> CreateThingAsync(JsonObject[] locations) => CreateAsync(_fixture, "Things", Thing(locations));

    private static JsonObject Thing(JsonObject[] locations) => new()
    {
        ["name"] = "Mobile sensor",
        ["description"] = "Synthetic",
        ["Locations"] = new JsonArray([.. locations])
    };

    private static JsonObject EarlierVisit(long thing, JsonObject[] locations)
    {
        foreach (var location in locations)
        {
            location["Things"] = new JsonArray(Reference(thing));
        }

        return new() { ["time"] = "2020-01-01T00:00:00Z", ["Thing"] = Reference(thing), ["Locations"] = new JsonArray([.. locations]) };
    }

    private static JsonObject InTestEncoding(string name)
    {
        var location = PointLocation(name, 0, 0);
        location["encodingType"] = "application/vnd.honua.test-location+json";
        return location;
    }
}
