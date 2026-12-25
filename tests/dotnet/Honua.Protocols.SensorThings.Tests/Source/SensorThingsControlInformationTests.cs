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
public sealed class SensorThingsControlInformationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // OGC 18-088 10.3.1: a value for a property that cannot be updated is ignored.
    [IntegrationTheory]
    [InlineData("Things", "description")]
    [InlineData("Locations", "description")]
    [InlineData("Datastreams", "description")]
    [InlineData("Sensors", "description")]
    [InlineData("ObservedProperties", "description")]
    [InlineData("FeaturesOfInterest", "description")]
    [InlineData("Observations", "result")]
    [InlineData("HistoricalLocations", "time")]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /sta/v1.1/Things({id})")]
    [Endpoint("PATCH /sta/v1.1/Datastreams({id})")]
    [Endpoint("PATCH /sta/v1.1/Observations({id})")]
    public async Task Patch_WithTheWholeEntityThatWasRead_ChangesOnlyTheEditedProperty(string set, string property)
    {
        await CreateRelatedEntitiesAsync();
        var path = $"{set}({Id((await ReadAsync(_fixture, set + "?$top=1"))["value"]![0]!)})";
        var entity = await ReadAsync(_fixture, path);
        entity[property] = property switch
        {
            "result" => JsonValue.Create(99.5),
            "time" => JsonValue.Create("2026-02-01T00:00:00+00:00"),
            _ => JsonValue.Create("Edited")
        };

        var (status, body) = await SendAsync(_fixture, (HttpMethod.Patch, path), entity);

        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(await ReadAsync(_fixture, path), entity).Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("""{"@iot.unknown":"x"}""")]
    [InlineData("""{"Sensors@iot.navigationLink":"x"}""")]
    [InlineData("""{"colour":"red"}""")]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /sta/v1.1/Things({id})")]
    public async Task Patch_WithAMemberThatThingsDoNotHave_IsRefused(string patch)
    {
        var (status, body) = await SendAsync(_fixture, (HttpMethod.Patch, "Things(1)"), JsonNode.Parse(patch)!.AsObject());

        status.Should().Be(HttpStatusCode.BadRequest, body);
    }

    private async Task CreateRelatedEntitiesAsync()
    {
        var feature = await CreateFeatureAsync(_fixture);
        await CreateAsync(_fixture, "Things(1)/Locations", PointLocation("Site", 8.4, 49));
        await CreateAsync(_fixture, "Observations", new JsonObject
        {
            ["result"] = 21.5,
            ["phenomenonTime"] = "2026-05-01T00:00:00Z",
            ["Datastream"] = Reference(1),
            ["FeatureOfInterest"] = Reference(feature)
        });
    }
}
