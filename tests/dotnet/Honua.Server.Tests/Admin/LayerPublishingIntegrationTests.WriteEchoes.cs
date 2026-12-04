// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

// Clients write back the representation they read. On an editable copy that representation carries
// the read-only primary key and source id, which must be accepted while unchanged.
public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OnEditableCopyWithCustomPrimaryKey_AcceptsTheReadBackFeature()
    {
        var item = await PublishEditableCopyAndReadFirstItemAsync();
        var itemUrl = $"/ogc/features/collections/{_layerId}/items/{item["id"]}";

        item["properties"]!["name"] = "Replaced with echo";
        (await PutGeoJsonAsync(itemUrl, item)).Should().Be(HttpStatusCode.OK);

        var withoutKey = item.DeepClone();
        withoutKey["properties"]!.AsObject().Remove("id");
        withoutKey["properties"]!["name"] = "Replaced without key";
        (await PutGeoJsonAsync(itemUrl, withoutKey)).Should().Be(HttpStatusCode.OK);

        var changedSource = item.DeepClone();
        changedSource["properties"]!["honua_source_id"] = -1;
        (await PutGeoJsonAsync(itemUrl, changedSource)).Should().Be(HttpStatusCode.BadRequest);

        using var readback = JsonDocument.Parse(await _client.GetStringAsync(itemUrl));
        readback.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("Replaced without key");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.ODataV4)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("PATCH /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task UpdateFeature_EchoingUnchangedReadOnlyFields_IsAppliedOnEveryProtocol()
    {
        await PublishEditableCopyAndReadFirstItemAsync();
        var featureServer = $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}";
        using var query = JsonDocument.Parse(await _client.GetStringAsync(
            $"{featureServer}/query?f=json&where=1%3D1&outFields=*&returnGeometry=false"));
        var attributes = JsonNode.Parse(query.RootElement.GetProperty("features")[0].GetProperty("attributes").GetRawText())!;
        attributes["name"] = "Echoed through applyEdits";
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["updates"] = new JsonArray(new JsonObject { ["attributes"] = attributes }).ToJsonString(),
        });
        using var applied = await _client.PostAsync($"{featureServer}/applyEdits", form);
        var appliedPayload = await applied.Content.ReadAsStringAsync();
        using (var appliedDocument = JsonDocument.Parse(appliedPayload))
        {
            appliedDocument.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(appliedPayload);
        }

        using var entities = JsonDocument.Parse(await _client.GetStringAsync($"/odata/Features({_layerId})?$top=1"));
        var entity = JsonNode.Parse(entities.RootElement.GetProperty("value")[0].GetRawText())!.AsObject();
        entity["name"] = "Echoed through OData";
        using var patch = new HttpRequestMessage(HttpMethod.Patch,
            $"/odata/Features(LayerId={_layerId},ObjectId={entity["ObjectId"]})")
        {
            Content = new StringContent(entity.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var patched = await _client.SendAsync(patch);
        patched.StatusCode.Should().Be(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> PublishEditableCopyAndReadFirstItemAsync()
    {
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Echo {_serviceName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            CreateEditableCopy = true
        }));
        using var items = JsonDocument.Parse(await _client.GetStringAsync($"/ogc/features/collections/{_layerId}/items?limit=1"));
        var item = JsonNode.Parse(items.RootElement.GetProperty("features")[0].GetRawText())!;
        item.AsObject().Remove("links");
        return item;
    }

    private async Task<HttpStatusCode> PutGeoJsonAsync(string url, JsonNode feature)
    {
        using var body = new StringContent(feature.ToJsonString(), Encoding.UTF8, "application/geo+json");
        using var response = await _client.PutAsync(url, body);
        return response.StatusCode;
    }
}
