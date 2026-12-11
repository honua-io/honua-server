// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerFeatureResourceTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private static readonly string LayerPath =
        $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}";

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}")]
    public async Task FeatureResource_KnownObjectId_ReturnsFeatureMatchingQuery()
    {
        var objectId = await FirstObjectIdAsync();
        using var expected = await GetJsonAsync($"{LayerPath}/query?objectIds={objectId}&outFields=*&f=json");
        var expectedFeature = expected.RootElement.GetProperty("features")[0];

        using var actual = await GetJsonAsync($"{LayerPath}/{objectId}?f=json");

        actual.RootElement.TryGetProperty("error", out _).Should().BeFalse(actual.RootElement.GetRawText());
        var feature = actual.RootElement.GetProperty("feature");
        AttributesOf(feature).Should().BeEquivalentTo(AttributesOf(expectedFeature));
        feature.GetProperty("geometry").GetRawText()
            .Should().Be(expectedFeature.GetProperty("geometry").GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}")]
    public async Task FeatureResource_ReturnGeometryFalseAndPjson_OmitsGeometry()
    {
        var objectId = await FirstObjectIdAsync();

        using var actual = await GetJsonAsync($"{LayerPath}/{objectId}?f=pjson&returnGeometry=false");

        var feature = actual.RootElement.GetProperty("feature");
        feature.GetProperty("attributes").ValueKind.Should().Be(JsonValueKind.Object);
        (feature.TryGetProperty("geometry", out var geometry) && geometry.ValueKind != JsonValueKind.Null)
            .Should().BeFalse(feature.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}")]
    public async Task FeatureResource_UnknownObjectId_ReturnsNotFoundEnvelope()
    {
        using var actual = await GetJsonAsync($"{LayerPath}/2147483646?f=json");

        actual.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404);
    }

    private async Task<long> FirstObjectIdAsync()
    {
        using var ids = await GetJsonAsync($"{LayerPath}/query?where=1%3D1&returnIdsOnly=true&f=json");
        return ids.RootElement.GetProperty("objectIds")[0].GetInt64();
    }

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        using var response = await fixture.Client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return JsonDocument.Parse(content);
    }

    private static Dictionary<string, string> AttributesOf(JsonElement feature)
        => feature.GetProperty("attributes").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetRawText());
}
