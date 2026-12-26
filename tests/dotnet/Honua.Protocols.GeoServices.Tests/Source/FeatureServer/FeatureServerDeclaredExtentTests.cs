// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerDeclaredExtentTests
{
    private static readonly MetadataV2Bbox _divergentDeclaredBbox = new()
    {
        West = 10.0,
        South = 10.0,
        East = 20.0,
        North = 20.0
    };

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{id}/FeatureServer/query")]
    public async Task Query_ReturnExtentOnly_WhenDeclaredBboxDiffersFromData_ReturnsDataExtent()
    {
        await using var fixture = new WebAppFixture().UsePrivateDatabase();
        await fixture.InitializeAsync();
        SetDeclaredBbox(fixture, _divergentDeclaredBbox);

        using var layerDoc = await GetJsonAsync(
            fixture,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?f=json&returnExtentOnly=true");
        AssertSeededCaliforniaExtent(layerDoc.RootElement);

        using var serviceDoc = await GetJsonAsync(
            fixture,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?f=json&returnExtentOnly=true");
        AssertSeededCaliforniaExtent(FindTestLayer(serviceDoc.RootElement));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{id}/FeatureServer/query")]
    public async Task Query_ReturnExtentOnly_OnEmptyLayerWithDeclaredBbox_OmitsExtent()
    {
        await using var fixture = new WebAppFixture().UsePrivateDatabase();
        await fixture.InitializeAsync();
        SetDeclaredBbox(fixture, _divergentDeclaredBbox);

        await using (var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM features WHERE layer_id = @layer;";
            command.Parameters.AddWithValue("layer", WebAppFixture.TestLayerId);
            await command.ExecuteNonQueryAsync();
        }

        using var layerDoc = await GetJsonAsync(
            fixture,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?f=json&returnExtentOnly=true");
        AssertOmittedExtent(layerDoc.RootElement);

        using var serviceDoc = await GetJsonAsync(
            fixture,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?f=json&returnExtentOnly=true");
        AssertOmittedExtent(FindTestLayer(serviceDoc.RootElement));
    }

    private static void SetDeclaredBbox(WebAppFixture fixture, MetadataV2Bbox bbox)
    {
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        var publication = snapshot.Graph.Publications.First(candidate =>
            candidate.LayerIndex == WebAppFixture.TestLayerId);
        var resources = snapshot.Graph.Resources.Select(resource =>
            resource.Metadata.Id == publication.ResourceId
                ? resource with
                {
                    Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with { Bbox = bbox }
                }
                : resource).ToArray();

        provider.SetGraph(
            snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Resources = resources },
            schema: fixture.CurrentSchema);
    }

    private static async Task<JsonDocument> GetJsonAsync(WebAppFixture fixture, string path)
    {
        using var response = await fixture.Client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return JsonDocument.Parse(content);
    }

    private static JsonElement FindTestLayer(JsonElement root)
        => root.GetProperty("layers")
            .EnumerateArray()
            .First(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId);

    private static void AssertSeededCaliforniaExtent(JsonElement payload)
    {
        payload.GetProperty("count").GetInt64().Should().Be(5);
        var extent = payload.GetProperty("extent");
        extent.GetProperty("xmin").GetDouble().Should().BeApproximately(-122.7, 0.01);
        extent.GetProperty("xmax").GetDouble().Should().BeApproximately(-121.9, 0.01);
        extent.GetProperty("ymin").GetDouble().Should().BeApproximately(37.3, 0.01);
        extent.GetProperty("ymax").GetDouble().Should().BeApproximately(37.8, 0.01);
    }

    private static void AssertOmittedExtent(JsonElement payload)
    {
        payload.GetProperty("count").GetInt64().Should().Be(0);
        payload.TryGetProperty("extent", out _).Should().BeFalse(
            "an empty layer must not return its declared bbox as a computed extent");
    }
}
