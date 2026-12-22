// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.SensorThings.ComponentTests;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsReadEndpointsTests : IClassFixture<SensorThingsComponentFixture>
{
    private readonly SensorThingsComponentFixture _fixture;

    public SensorThingsReadEndpointsTests(SensorThingsComponentFixture fixture) => _fixture = fixture;

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /sta/v1.1")]
    public async Task ServiceRoot_ReturnsDiscoverableEntitySets()
    {
        await AssertDiscoverableServiceRootAsync("/sta/v1.1");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /sta/v1.1")]
    public async Task ServiceRoot_WithTrailingSlash_ReturnsDiscoverableEntitySets()
    {
        await AssertDiscoverableServiceRootAsync("/sta/v1.1/");
    }

    private async Task AssertDiscoverableServiceRootAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("serverSettings").ValueKind.Should().Be(JsonValueKind.Object);
        document.RootElement.GetProperty("serverSettings").GetProperty("conformance").ValueKind.Should().Be(JsonValueKind.Array);
        var entitySets = document.RootElement.GetProperty("value").EnumerateArray().ToArray();
        entitySets.Select(entitySet => entitySet.GetProperty("name").GetString()).Should()
            .BeEquivalentTo("Things", "Sensors", "ObservedProperties", "Datastreams", "Observations", "Locations", "HistoricalLocations", "FeaturesOfInterest");

        foreach (var entitySet in entitySets)
        {
            var name = entitySet.GetProperty("name").GetString();
            var url = entitySet.GetProperty("url").GetString();
            url.Should().NotBeNullOrWhiteSpace();
            var uri = new Uri(_fixture.Client.BaseAddress!, url!);
            uri.AbsolutePath.Should().Be($"/sta/v1.1/{name}");
            using var collectionResponse = await _fixture.Client.GetAsync(uri);
            collectionResponse.StatusCode.Should().Be(HttpStatusCode.OK, "the advertised {0} link must resolve", name);
            using var collection = JsonDocument.Parse(await collectionResponse.Content.ReadAsStringAsync());
            collection.RootElement.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Array);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things")]
    public async Task Things_ReturnsConformanceShapedCollection()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Things");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("value", out var value).Should().BeTrue();
        value.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/Things({id})")]
    public async Task Things_ById_ReturnsEntityEnvelope()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Things(1)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("@iot.id").GetInt64().Should().Be(1);
        doc.RootElement.GetProperty("@iot.selfLink").GetString().Should().Contain("/sta/v1.1/Things(1)");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Sensors")]
    public async Task Sensors_ReturnsCollection()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Sensors");
        await AssertCollectionResponseAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/Sensors({id})")]
    public async Task Sensors_ById_ReturnsEntity()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Sensors(1)");
        await AssertEntityResponseAsync(response, 1);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/ObservedProperties")]
    public async Task ObservedProperties_ReturnsCollection()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/ObservedProperties");
        await AssertCollectionResponseAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/ObservedProperties({id})")]
    public async Task ObservedProperties_ById_ReturnsEntity()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/ObservedProperties(1)");
        await AssertEntityResponseAsync(response, 1);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams")]
    public async Task Datastreams_ReturnsCollectionWithNavigationLinks()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Datastreams");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var first = doc.RootElement.GetProperty("value").EnumerateArray().First();
        first.GetProperty("Observations@iot.navigationLink").GetString().Should().Contain("/Observations");
        first.GetProperty("unitOfMeasurement").GetProperty("symbol").GetString().Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/Datastreams({id})")]
    public async Task Datastreams_ById_ReturnsEntity()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Datastreams(1)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("@iot.id").GetInt64().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/Datastreams({id})")]
    public async Task Datastreams_WithExpandObservations_InlinesObservations()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Datastreams(1)?$expand=Observations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("Observations", out var observations).Should().BeTrue();
        observations.ValueKind.Should().Be(JsonValueKind.Array);
        observations.GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams({id})/Observations")]
    public async Task DatastreamObservations_OrderByDescending_ReturnsObservations()
    {
        var response = await _fixture.Client.GetAsync(
            "/sta/v1.1/Datastreams(1)/Observations?$orderby=phenomenonTime desc&$top=5");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var observations = doc.RootElement.GetProperty("value");
        observations.GetArrayLength().Should().BeGreaterThan(0);

        var times = observations.EnumerateArray()
            .Select(o => o.GetProperty("phenomenonTime").GetString())
            .ToList();
        times.Should().BeInDescendingOrder();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task Observations_ReturnsCollection()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Observations?$top=10");
        await AssertCollectionResponseAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task Observations_WithResultFilter_FiltersByResult()
    {
        var filter = Uri.EscapeDataString("result gt 20");
        var response = await _fixture.Client.GetAsync($"/sta/v1.1/Observations?$filter={filter}&$top=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var observation in doc.RootElement.GetProperty("value").EnumerateArray())
        {
            observation.GetProperty("result").GetDouble().Should().BeGreaterThan(20);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task Observations_InvalidFilter_Returns400()
    {
        var filter = Uri.EscapeDataString("nonexistent gt 1");
        var response = await _fixture.Client.GetAsync($"/sta/v1.1/Observations?$filter={filter}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        doc.RootElement.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private static async Task AssertCollectionResponseAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("value", out var value).Should().BeTrue();
        value.ValueKind.Should().Be(JsonValueKind.Array);
        value.GetArrayLength().Should().BeGreaterThan(0);
    }

    private static async Task AssertEntityResponseAsync(HttpResponseMessage response, long expectedId)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("@iot.id").GetInt64().Should().Be(expectedId);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /sta/v1.1/Observations({id})")]
    public async Task Observations_ById_ReturnsEntity()
    {
        var response = await _fixture.Client.GetAsync("/sta/v1.1/Observations(1)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("Datastream@iot.navigationLink").GetString().Should().Contain("/Datastream");
    }
}
