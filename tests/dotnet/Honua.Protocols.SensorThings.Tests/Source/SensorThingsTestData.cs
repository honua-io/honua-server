// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

internal static class SensorThingsTestData
{
    internal static WebAppFixture InstalledHost()
        => new WebAppFixture().UseInstalledSchema().UseSeed("tests/seed/sensorthings.yaml");

    internal static WebAppFixture PublicReadHost()
        => InstalledHost().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting("SensorThings:AllowAnonymousReads", "true");
        });

    internal static async Task<(HttpStatusCode Status, string Body)> SendAsync(WebAppFixture fixture, (HttpMethod Method, string Path) target, JsonObject body)
    {
        using var admin = fixture.CreateAdminClient();
        using var request = new HttpRequestMessage(target.Method, "/sta/v1.1/" + target.Path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var response = await admin.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    internal static async Task<long> CreateAsync(WebAppFixture fixture, string path, JsonObject body)
    {
        var (status, answer) = await SendAsync(fixture, (HttpMethod.Post, path), body);
        status.Should().Be(HttpStatusCode.Created, answer);
        return Id(JsonNode.Parse(answer)!);
    }

    internal static async Task<JsonObject> ReadAsync(WebAppFixture fixture, string path)
    {
        using var response = await fixture.Client.GetAsync(path.Contains("/sta/v1.1/", StringComparison.Ordinal) ? path : "/sta/v1.1/" + path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }

    internal static async Task<long> CountAsync(WebAppFixture fixture, string set)
        => (await ReadAsync(fixture, set + "?$count=true&$top=1"))["@iot.count"]!.GetValue<long>();

    internal static async Task<string[]> ReadNamesAsync(WebAppFixture fixture, string path)
        => [.. (await ReadAsync(fixture, path))["value"]!.AsArray().Select(static entity => entity!["name"]!.GetValue<string>())];

    internal static long Id(JsonNode entity) => entity["@iot.id"]!.GetValue<long>();

    internal static JsonObject Reference(long id) => new() { ["@iot.id"] = id };

    internal static JsonObject PointLocation(string name, double longitude, double latitude) => new()
    {
        ["name"] = name,
        ["description"] = "Synthetic test location",
        ["encodingType"] = "application/geo+json",
        ["location"] = new JsonObject { ["type"] = "Point", ["coordinates"] = new JsonArray(longitude, latitude) }
    };

    internal static JsonObject MeasurementDatastream(string name, JsonObject thing) => new()
    {
        ["name"] = name,
        ["description"] = "Synthetic measurement",
        ["observationType"] = "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement",
        ["unitOfMeasurement"] = new JsonObject { ["name"] = "Celsius", ["symbol"] = "C", ["definition"] = "https://example.test/celsius" },
        ["Thing"] = thing,
        ["Sensor"] = Reference(1),
        ["ObservedProperty"] = Reference(1)
    };

    internal static async Task<long> CreateFeatureAsync(WebAppFixture fixture)
    {
        using var admin = fixture.CreateAdminClient();
        using var content = new StringContent("""
            {"name":"Test sampling site","description":"Explicit synthetic integration-test site",
             "encodingType":"application/vnd.geo+json","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"fixture":true}}}
            """, Encoding.UTF8, "application/json");
        using var response = await admin.PostAsync("/sta/v1.1/FeaturesOfInterest", content);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("@iot.id").GetInt64();
    }

    internal static StringContent ObservationJson(string json, long featureId)
    {
        var root = JsonNode.Parse(json)!;
        if (root is JsonObject body && body.ContainsKey("result")) body["FeatureOfInterest"] ??= new JsonObject { ["@iot.id"] = featureId };
        if (root["value"] is JsonArray bulk)
            foreach (var item in bulk.OfType<JsonObject>()) item["FeatureOfInterest"] ??= new JsonObject { ["@iot.id"] = featureId };
        return new StringContent(root.ToJsonString(), Encoding.UTF8, "application/json");
    }
}
