// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerSpatialLimitsTests : IClassFixture<FeatureServerSpatialLimitsTests.Fixture>
{
    public sealed class Fixture : IAsyncLifetime
    {
        public WebAppFixture App { get; } = new WebAppFixture()
            .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, configBuilder) =>
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Limits:Query:MaxBboxAreaSqKm"] = "10"
                })));

        public Task InitializeAsync() => App.InitializeAsync();

        public Task DisposeAsync() => App.DisposeAsync();
    }

    private readonly WebAppFixture _fixture;

    public FeatureServerSpatialLimitsTests(Fixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithBoundingBoxExceedingConfiguredAreaLimit_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            "?geometry=-180,-90,180,90&geometryType=esriGeometryEnvelope&spatialRel=esriSpatialRelIntersects&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Geometry bounding box area");
        content.Should().Contain("exceeds maximum allowed area");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithBoundingBoxWithinConfiguredAreaLimit_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            "?geometry=-122.4200,37.7700,-122.4100,37.7800&geometryType=esriGeometryEnvelope&spatialRel=esriSpatialRelIntersects&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var doc = System.Text.Json.JsonDocument.Parse(content);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse($"unexpected GeoServices error: {content}");
        doc.RootElement.TryGetProperty("features", out var features).Should().BeTrue(content);
        features.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithDatelineCrossingEnvelope_ReturnsSuccess()
    {
        var geometry = Uri.EscapeDataString("""{"xmin":170,"ymin":-10,"xmax":-170,"ymax":10}""");

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?geometry={geometry}&geometryType=esriGeometryEnvelope&spatialRel=esriSpatialRelIntersects&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var doc = System.Text.Json.JsonDocument.Parse(content);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse($"unexpected GeoServices error: {content}");
        doc.RootElement.TryGetProperty("features", out var features).Should().BeTrue(content);
        features.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Array);
    }

    // The limit is 10 sq km. Each geometry below covers under 10 sq km only when the CRS unit is read
    // from the server's CRS definitions: 10,000 US survey feet squared is 9.29 sq km, 10,000 metres
    // squared would be 100 sq km.
    [IntegrationTheory]
    [InlineData("geometry=6250000,1850000,6260000,1860000&geometryType=esriGeometryEnvelope&inSR=2230")]
    [InlineData("geometry=%7B%22x%22%3A6255000%2C%22y%22%3A1855000%2C%22spatialReference%22%3A%7B%22wkid%22%3A2230%7D%7D&geometryType=esriGeometryPoint")]
    [InlineData("geometry=500000,4000000,503000,4003000&geometryType=esriGeometryEnvelope&inSR=26915")]
    [InlineData("geometry=500000,4000000&geometryType=esriGeometryPoint&inSR=26915")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithStatePlaneOrUtmGeometryWithinAreaLimit_ReturnsSuccess(string geometryParameters)
    {
        var content = await QueryAsync(geometryParameters);

        content.Should().NotContain("\"error\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithStatePlaneEnvelopeOverAreaLimit_NamesTheLimitAndSetting()
    {
        var content = await QueryAsync("geometry=6250000,1850000,6270000,1870000&geometryType=esriGeometryEnvelope&inSR=2230");

        content.Should().Contain("exceeds maximum allowed area (10.00 sq km)");
        content.Should().Contain("Limits:Query:MaxBboxAreaSqKm");
    }

    private async Task<string> QueryAsync(string geometryParameters)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?{geometryParameters}&spatialRel=esriSpatialRelIntersects&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }
}
