// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Protocol(TestProtocols.MapServer)]
[Collection("Database")]
public sealed class MapServerQueryLimitsTests : IClassFixture<MapServerQueryLimitsTests.Fixture>
{
    public sealed class Fixture : IAsyncLifetime
    {
        private static readonly LimitsOptions Limits = new()
        {
            Query = new QueryLimits
            {
                MaxRecordCount = 2
            }
        };

        public WebAppFixture App { get; } =
            new WebAppFixture().ReplaceService<IOptions<LimitsOptions>>(Options.Create(Limits));

        public Task InitializeAsync() => App.InitializeAsync();

        public Task DisposeAsync() => App.DisposeAsync();
    }

    private readonly WebAppFixture _fixture;

    public MapServerQueryLimitsTests(Fixture fixture) => _fixture = fixture.App;

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    public async Task MapServer_Metadata_WithCustomMaxRecordCount_AdvertisesConfiguredLimit()
    {
        var response = await _fixture.Client.GetAsync($"/rest/services/{WebAppFixture.TestServiceId}/MapServer?f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var service = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.MapServerResponse);

        service.Should().NotBeNull();
        service!.MaxRecordCount.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Identify)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    public async Task MapServer_Identify_WithConfiguredMaxRecordCount_AppliesGlobalCap()
    {
        var geometry = Uri.EscapeDataString("{\"xmin\":-180,\"ymin\":-90,\"xmax\":180,\"ymax\":90}");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/identify?geometry={geometry}&geometryType=esriGeometryEnvelope&sr=4326&mapExtent=-180,-90,180,90&imageDisplay=800,600,96&layers=all&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var identify = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.IdentifyResponse);

        identify.Should().NotBeNull();
        identify!.Results.Should().HaveCount(2);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    public async Task MapServer_Find_WithConfiguredMaxRecordCount_AppliesGlobalCap()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/find?searchText=Feature&layers=0,1,2&searchFields=name&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var find = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.FindResponse);

        find.Should().NotBeNull();
        find!.Results.Should().HaveCount(2);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/query")]
    public async Task MapServer_LayerQuery_PostWithEmptyBodyAndQueryString_ReturnsFeatures()
    {
        using var emptyContent = new ByteArrayContent([]);
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&f=json",
            emptyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}", content);
        var queryResponse = JsonSerializer.Deserialize(content, FeatureServerJsonContext.Default.QueryResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.Features.Should().NotBeNull().And.NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/query")]
    public async Task MapServer_ServiceQuery_PostWithEmptyBodyAndQueryString_ReturnsFeatures()
    {
        using var emptyContent = new ByteArrayContent([]);
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/query?layerId={WebAppFixture.TestLayerId}&where=1%3D1&f=json",
            emptyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}", content);
        var queryResponse = JsonSerializer.Deserialize(content, FeatureServerJsonContext.Default.QueryResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.Features.Should().NotBeNull().And.NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/generateRenderer")]
    public async Task MapServer_ServiceGenerateRenderer_PostWithEmptyBodyAndQueryString_ReturnsSimpleRenderer()
    {
        using var emptyContent = new ByteArrayContent([]);
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/generateRenderer?layer={WebAppFixture.TestLayerId}&f=json",
            emptyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}", content);
        document.RootElement.GetProperty("type").GetString().Should().Be("simple");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/generateRenderer")]
    public async Task MapServer_LayerGenerateRenderer_PostWithEmptyBodyAndQueryString_ReturnsClassBreaksRenderer()
    {
        var classificationDef = Uri.EscapeDataString(
            """{"type":"classBreaksDef","classificationField":"objectid","classificationMethod":"esriClassifyEqualInterval","breakCount":3}""");
        using var emptyContent = new ByteArrayContent([]);
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/{WebAppFixture.TestLayerId}/generateRenderer?classificationDef={classificationDef}&f=json",
            emptyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}", content);
        document.RootElement.GetProperty("type").GetString().Should().Be("classBreaks");
        document.RootElement.GetProperty("field").GetString().Should().Be("objectid");
        document.RootElement.GetProperty("classBreakInfos").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/queryRelatedRecords")]
    public async Task MapServer_LayerQueryRelatedRecords_PostWithEmptyBodyAndQueryString_ReturnsRelatedRecordGroups()
    {
        using var emptyContent = new ByteArrayContent([]);
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/{WebAppFixture.TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId=1&f=json",
            emptyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}", content);
        var queryResponse = JsonSerializer.Deserialize(content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().NotBeNull().And.HaveCount(1);
    }
}
