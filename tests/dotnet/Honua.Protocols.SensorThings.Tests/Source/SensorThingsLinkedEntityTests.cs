// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Features.Protocols.SensorThings.SensorThingsTestData;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsLinkedEntityTests : IAsyncLifetime
{
    public enum SentAs
    {
        IdOnly,
        WholeEntity
    }

    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(SentAs.IdOnly)]
    [InlineData(SentAs.WholeEntity)]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Datastreams")]
    public async Task CreateDatastream_LinksTheThingWhoseIdWasSent(SentAs form)
    {
        var stored = await ReadAsync(_fixture, "Things(1)");
        var things = await CountAsync(_fixture, "Things");
        var thing = form == SentAs.WholeEntity
            ? new JsonObject { ["@iot.id"] = 1, ["name"] = "Another name", ["description"] = "Fetched and changed" }
            : Reference(1);

        var datastream = await CreateAsync(_fixture, "Datastreams", MeasurementDatastream("Linked", thing));

        var linked = await ReadAsync(_fixture, $"Datastreams({datastream})/Thing");
        (Id(linked), await CountAsync(_fixture, "Things")).Should().Be((1L, things), "the request names Thing 1, which exists");
        JsonNode.DeepEquals(linked, stored).Should().BeTrue("a link leaves the stored entity as it is");
    }

    [IntegrationTheory]
    [InlineData(SentAs.IdOnly)]
    [InlineData(SentAs.WholeEntity)]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Observations")]
    public async Task CreateObservation_LinksTheDatastreamWhoseIdWasSent(SentAs form)
    {
        var feature = await CreateFeatureAsync(_fixture);
        var datastreams = await CountAsync(_fixture, "Datastreams");
        var datastream = form == SentAs.WholeEntity ? await ReadAsync(_fixture, "Datastreams(1)") : Reference(1);

        var observation = await CreateAsync(_fixture, "Observations", new JsonObject
        {
            ["result"] = 21.5,
            ["phenomenonTime"] = "2026-05-01T00:00:00Z",
            ["Datastream"] = datastream,
            ["FeatureOfInterest"] = Reference(feature)
        });

        Id(await ReadAsync(_fixture, $"Observations({observation})/Datastream")).Should().Be(1);
        (await CountAsync(_fixture, "Datastreams")).Should().Be(datastreams);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Things")]
    public async Task CreateThing_WithFetchedMembersOfItsCollections_LinksThem()
    {
        var location = await CreateAsync(_fixture, "Locations", PointLocation("Shared", 8.4, 49));
        var locations = await CountAsync(_fixture, "Locations");
        var datastreams = await CountAsync(_fixture, "Datastreams");

        var thing = await CreateAsync(_fixture, "Things", new JsonObject
        {
            ["name"] = "Replacement station",
            ["description"] = "Synthetic",
            ["Locations"] = new JsonArray(await ReadAsync(_fixture, $"Locations({location})")),
            ["Datastreams"] = new JsonArray(await ReadAsync(_fixture, "Datastreams(1)"))
        });

        Id((await ReadAsync(_fixture, $"Things({thing})/Locations"))["value"]!.AsArray().Single()!).Should().Be(location);
        Id((await ReadAsync(_fixture, $"Things({thing})/Datastreams"))["value"]!.AsArray().Single()!).Should().Be(1);
        (await ReadAsync(_fixture, "Things(1)/Datastreams"))["value"]!.AsArray().Should().BeEmpty("a Datastream belongs to one Thing");
        (await CountAsync(_fixture, "Locations"), await CountAsync(_fixture, "Datastreams")).Should().Be((locations, datastreams));
    }

    [IntegrationTheory]
    [InlineData("""{"@iot.id":987654}""")]
    [InlineData("""{"@iot.id":987654,"description":"Incomplete"}""")]
    [Operation(Operations.Create)]
    [Endpoint("POST /sta/v1.1/Datastreams")]
    public async Task CreateDatastream_WithAnUnknownThingId_IsRefused(string thing)
    {
        var datastreams = await CountAsync(_fixture, "Datastreams");

        var (status, body) = await SendAsync(
            _fixture, (HttpMethod.Post, "Datastreams"), MeasurementDatastream("Unlinked", JsonNode.Parse(thing)!.AsObject()));

        status.Should().Be(HttpStatusCode.BadRequest, body);
        (await CountAsync(_fixture, "Datastreams")).Should().Be(datastreams);
    }
}
