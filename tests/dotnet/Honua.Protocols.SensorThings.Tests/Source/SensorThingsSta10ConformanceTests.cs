// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsSta10ConformanceTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = SensorThingsTestData.InstalledHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams({id})/Observations")]
    [Endpoint("GET /sta/v1.1/Observations({id})/resultTime")]
    [Endpoint("GET /sta/v1.1/Locations")]
    [Endpoint("GET /sta/v1.1/FeaturesOfInterest")]
    public async Task Sta10CiteConformance_QueryPriorityNullPropertyAndGeometryOrderBy()
    {
        var locationA = await CreateAsync("Locations", Location("STA Loc A"));
        var locationB = await CreateAsync("Locations", Location("STA Loc B"));
        var thing = await CreateAsync("Things", new JsonObject { ["name"] = "STA Thing", ["description"] = "STA 1.0 CITE", ["Locations"] = new JsonArray(Reference(Id(locationA))) });
        var stream = await CreateAsync("Datastreams", Datastream(Id(thing), "STA Stream"));
        var feature = await CreateAsync("FeaturesOfInterest", new JsonObject { ["name"] = "STA FoI", ["description"] = "FoI", ["encodingType"] = "application/vnd.geo+json", ["feature"] = locationA["location"]!.DeepClone() });
        var firstObsId = await SeedNumberedObservationsAsync(Id(stream), Id(feature), 12);

        var priority = await ReadAsync(
            $"Datastreams({Id(stream)})/Observations?$count=true&$top=1&$skip=2&$orderby={Uri.EscapeDataString("phenomenonTime asc")}&$filter={Uri.EscapeDataString("result gt '3'")}");
        priority["@iot.count"]!.GetValue<long>().Should().Be(6);
        priority["value"]!.AsArray().Should().ContainSingle();
        priority["value"]![0]!["result"]!.GetValue<int>().Should().Be(6);

        var nullResultTime = await ReadAsync($"Observations({firstObsId})/resultTime");
        nullResultTime.Count.Should().Be(1);
        nullResultTime.ContainsKey("resultTime").Should().BeTrue();
        nullResultTime["resultTime"].Should().BeNull();

        var orderedLocations = await ReadAsync($"Locations?$filter={Uri.EscapeDataString($"id eq {Id(locationA)} or id eq {Id(locationB)}")}&$orderby={Uri.EscapeDataString("location asc")}");
        orderedLocations["value"]!.AsArray().Should().HaveCount(2);
        var orderedFeatures = await ReadAsync($"FeaturesOfInterest?$filter={Uri.EscapeDataString($"id eq {Id(feature)}")}&$orderby={Uri.EscapeDataString("feature desc")}");
        orderedFeatures["value"]!.AsArray().Should().ContainSingle();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /sta/v1.1/Locations({id})")]
    [Endpoint("PATCH /sta/v1.1/Observations({id})")]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task PatchLocation_ReplacesGeoJsonPayloadAndRejectsInvalidNavigatedFilterLiterals()
    {
        using var admin = _fixture.CreateAdminClient();
        var location = await CreateAsync("Locations", Location("Replaceable GeoJSON"));
        using var featurePatchBody = Body(new JsonObject { ["location"] = FeatureGeoJson(-122.4, 37.8) });
        using var patchResponse = await admin.PatchAsync($"/sta/v1.1/Locations({Id(location)})", featurePatchBody);
        patchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedLocation = (await ReadAsync($"Locations({Id(location)})"))["location"]!.AsObject();
        updatedLocation["type"]!.GetValue<string>().Should().Be("Feature");
        updatedLocation.ContainsKey("coordinates").Should().BeFalse("PATCH must replace GeoJSON location payloads rather than merging old Point coordinates");

        var observation = await CreateSingleObservationAsync("TimeCheck", 10);
        using var badResultTimeBody = Body(new JsonObject { ["resultTime"] = "2026-01-01T00:00:00Z/2026-01-02T00:00:00Z" });
        using var badResultTime = await admin.PatchAsync($"/sta/v1.1/Observations({Id(observation)})", badResultTimeBody);
        badResultTime.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var badNavId = await admin.GetAsync("/sta/v1.1/Observations?$filter=" + Uri.EscapeDataString("Datastream/id eq 'abc'"));
        badNavId.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var badTimestamp = await admin.GetAsync("/sta/v1.1/Observations?$filter=" + Uri.EscapeDataString("phenomenonTime eq 123"));
        badTimestamp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things")]
    public async Task BatchedExpand_MultiParentMultiLevelExpandWithCount_PreservesPerParentPagingAndOrder()
    {
        var (idA, idB, idC) = await SeedBatchedExpandGraphAsync();
        var filter = $"id eq {idA} or id eq {idB} or id eq {idC}";
        var expand = "Datastreams($top=1;$count=true;$orderby=name asc;$expand=Observations($top=1;$count=true;$orderby=result desc))";
        var page = await ReadAsync($"Things?$filter={Uri.EscapeDataString(filter)}&$orderby={Uri.EscapeDataString("name asc")}&$expand={Uri.EscapeDataString(expand)}");

        var items = page["value"]!.AsArray();
        items.Should().HaveCount(3);
        AssertExpandedThing(items[0]!.AsObject(), (2, true, "Alpha", 2, 42));
        AssertExpandedThing(items[1]!.AsObject(), (1, false, "Gamma", 1, 7));

        var emptyThing = items[2]!.AsObject();
        emptyThing["Datastreams@iot.count"]!.GetValue<long>().Should().Be(0);
        emptyThing["Datastreams"]!.AsArray().Should().BeEmpty();
    }

    private async Task<(long A, long B, long C)> SeedBatchedExpandGraphAsync()
    {
        var thingA = await CreateAsync("Things", new JsonObject { ["name"] = "BatchExpandA", ["description"] = "A" });
        var thingB = await CreateAsync("Things", new JsonObject { ["name"] = "BatchExpandB", ["description"] = "B" });
        var thingC = await CreateAsync("Things", new JsonObject { ["name"] = "BatchExpandC", ["description"] = "C" });
        var dsA1 = await CreateAsync("Datastreams", Datastream(Id(thingA), "Alpha"));
        _ = await CreateAsync("Datastreams", Datastream(Id(thingA), "Beta"));
        var dsB1 = await CreateAsync("Datastreams", Datastream(Id(thingB), "Gamma"));
        var feature = await SensorThingsTestData.CreateFeatureAsync(_fixture);

        await CreateObservationAsync(Id(dsA1), feature, (5, "2026-02-01T00:00:00Z"));
        await CreateObservationAsync(Id(dsA1), feature, (42, "2026-02-02T00:00:00Z"));
        await CreateObservationAsync(Id(dsB1), feature, (7, "2026-02-03T00:00:00Z"));
        return (Id(thingA), Id(thingB), Id(thingC));
    }

    private static void AssertExpandedThing(
        JsonObject thing,
        (long StreamCount, bool HasNextLink, string FirstStream, long ObsCount, int TopResult) expected)
    {
        thing["Datastreams@iot.count"]!.GetValue<long>().Should().Be(expected.StreamCount);
        thing.ContainsKey("Datastreams@iot.nextLink").Should().Be(expected.HasNextLink);
        var stream = thing["Datastreams"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        stream["name"]!.GetValue<string>().Should().Be(expected.FirstStream);
        stream["Observations@iot.count"]!.GetValue<long>().Should().Be(expected.ObsCount);
        var obs = stream["Observations"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        obs["result"]!.GetValue<int>().Should().Be(expected.TopResult);
    }

    private async Task<long> SeedNumberedObservationsAsync(long streamId, long featureId, int count)
    {
        long firstId = 0;
        for (var i = 1; i <= count; i++)
        {
            var obs = await CreateObservationAsync(streamId, featureId, (i, $"2015-03-{i:D2}T00:00:00Z"));
            if (firstId == 0) firstId = Id(obs);
        }

        return firstId;
    }

    private async Task<JsonObject> CreateSingleObservationAsync(string name, int result)
    {
        var thing = await CreateAsync("Things", new JsonObject { ["name"] = name, ["description"] = name });
        var stream = await CreateAsync("Datastreams", Datastream(Id(thing), name));
        var feature = await SensorThingsTestData.CreateFeatureAsync(_fixture);
        return await CreateObservationAsync(Id(stream), feature, (result, "2026-01-01T00:00:00Z"));
    }

    private Task<JsonObject> CreateObservationAsync(long streamId, long featureId, (int Result, string PhenomenonTime) spec) =>
        CreateAsync("Observations", new JsonObject
        {
            ["result"] = spec.Result,
            ["phenomenonTime"] = spec.PhenomenonTime,
            ["Datastream"] = Reference(streamId),
            ["FeatureOfInterest"] = Reference(featureId)
        });

    private async Task<JsonObject> CreateAsync(string set, JsonObject body)
    {
        using var admin = _fixture.CreateAdminClient();
        using var content = Body(body);
        using var response = await admin.PostAsync($"/sta/v1.1/{set}", content);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private async Task<JsonObject> ReadAsync(string path)
    {
        using var admin = _fixture.CreateAdminClient();
        using var response = await admin.GetAsync($"/sta/v1.1/{path}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static StringContent Body(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");
    private static long Id(JsonObject entity) => entity["@iot.id"]!.GetValue<long>();
    private static JsonObject Reference(long id) => new() { ["@iot.id"] = id };

    private static JsonObject Location(string name) => new()
    {
        ["name"] = name,
        ["description"] = name,
        ["encodingType"] = "application/geo+json",
        ["location"] = new JsonObject { ["type"] = "Point", ["coordinates"] = new JsonArray(-157.858, 21.306) }
    };

    private static JsonObject FeatureGeoJson(double lon, double lat) => new()
    {
        ["type"] = "Feature",
        ["geometry"] = new JsonObject { ["type"] = "Point", ["coordinates"] = new JsonArray(lon, lat) },
        ["properties"] = new JsonObject { ["label"] = "SF" }
    };

    private static JsonObject Datastream(long thingId, string name) => new()
    {
        ["name"] = name,
        ["description"] = name,
        ["observationType"] = "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement",
        ["unitOfMeasurement"] = new JsonObject { ["name"] = "Count", ["symbol"] = "1", ["definition"] = "https://example.org/unit/count" },
        ["Thing"] = Reference(thingId),
        ["Sensor"] = Reference(1),
        ["ObservedProperty"] = Reference(1)
    };
}
