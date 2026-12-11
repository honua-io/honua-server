// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerWriteRoundTripTests(EditableLayerRoundTrip roundTrip)
    : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private readonly HttpClient _client = roundTrip.Host.CreateAdminClient();
    private readonly PublishedEditableLayer _layer = roundTrip.Layer;

    public void Dispose() => _client.Dispose();

    private string ServiceUrl => $"/rest/services/{_layer.ServiceName}/FeatureServer";

    private string LayerUrl => $"{ServiceUrl}/{_layer.LayerIndex}";

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.FeatureServer, "applyEdits")]
    public async Task LayerApplyEdits_InsertUpdateDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var objectIdField = await ObjectIdFieldAsync();

        var objectId = await ApplyLayerEditsAsync("adds", "addResults", new JsonArray(NewFeature("added")));
        (await ReadNamesAsync(objectId)).Should().Equal("added");

        await ApplyLayerEditsAsync("updates", "updateResults",
            new JsonArray(new JsonObject { ["attributes"] = new JsonObject { [objectIdField] = objectId, ["name"] = "updated" } }));
        (await ReadNamesAsync(objectId)).Should().Equal("updated");

        await ApplyLayerEditsAsync("deletes", "deleteResults", objectId.ToString(CultureInfo.InvariantCulture));
        (await ReadNamesAsync(objectId)).Should().BeEmpty();

        await AssertOutboxCarriesCatalogLayerIdAsync(objectId);
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.FeatureServer, "applyEdits")]
    public async Task ServiceApplyEdits_InsertUpdateDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var objectIdField = await ObjectIdFieldAsync();

        var objectId = await ApplyServiceEditsAsync("adds", "addResults", new JsonArray(NewFeature("added")));
        (await ReadNamesAsync(objectId)).Should().Equal("added");

        await ApplyServiceEditsAsync("updates", "updateResults",
            new JsonArray(new JsonObject { ["attributes"] = new JsonObject { [objectIdField] = objectId, ["name"] = "updated" } }));
        (await ReadNamesAsync(objectId)).Should().Equal("updated");

        await ApplyServiceEditsAsync("deletes", "deleteResults", new JsonArray(objectId));
        (await ReadNamesAsync(objectId)).Should().BeEmpty();

        await AssertOutboxCarriesCatalogLayerIdAsync(objectId);
    }

    private async Task AssertOutboxCarriesCatalogLayerIdAsync(long objectId)
    {
        var outbox = await roundTrip.ReadOutboxAsync(objectId);
        outbox.Select(row => row.Operation).Should().Equal("create", "update", "delete");
        outbox.Should().OnlyContain(row => row.LayerId == _layer.CatalogLayerId && row.JoinedChangeLogLayerId == _layer.CatalogLayerId);
    }

    private static JsonObject NewFeature(string name) => new()
    {
        ["geometry"] = new JsonObject { ["x"] = -157.81, ["y"] = 21.31, ["spatialReference"] = new JsonObject { ["wkid"] = 4326 } },
        ["attributes"] = new JsonObject { ["name"] = name },
    };

    private async Task<string> ObjectIdFieldAsync()
    {
        using var layer = JsonDocument.Parse(await _client.GetStringAsync($"{LayerUrl}?f=json"));
        return layer.RootElement.GetProperty("objectIdField").GetString()!;
    }

    private async Task<long> ApplyLayerEditsAsync(string edit, string results, JsonNode value)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            [edit] = value is JsonValue ? value.GetValue<string>() : value.ToJsonString(),
        });
        return await SucceededObjectIdAsync(await _client.PostAsync($"{LayerUrl}/applyEdits", form), results);
    }

    private async Task<long> ApplyServiceEditsAsync(string edit, string results, JsonArray value)
    {
        var edits = new JsonArray(new JsonObject { ["id"] = _layer.LayerIndex, [edit] = value });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["edits"] = edits.ToJsonString(),
        });
        using var response = await _client.PostAsync($"{ServiceUrl}/applyEdits", form);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.ValueKind.Should().Be(JsonValueKind.Array, payload);
        var layerResult = document.RootElement.EnumerateArray().Should()
            .ContainSingle(result => result.GetProperty("id").GetInt32() == _layer.LayerIndex, payload).Subject;
        return SucceededObjectId(layerResult, results, payload);
    }

    private static async Task<long> SucceededObjectIdAsync(HttpResponseMessage response, string results)
    {
        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
            using var document = JsonDocument.Parse(payload);
            return SucceededObjectId(document.RootElement, results, payload);
        }
    }

    private static long SucceededObjectId(JsonElement editResults, string results, string payload)
    {
        var result = editResults.GetProperty(results).EnumerateArray().Should().ContainSingle(payload).Subject;
        result.GetProperty("success").GetBoolean().Should().BeTrue(payload);
        return result.GetProperty("objectId").GetInt64();
    }

    private async Task<string?[]> ReadNamesAsync(long objectId)
    {
        using var query = JsonDocument.Parse(await _client.GetStringAsync(
            $"{LayerUrl}/query?f=json&objectIds={objectId}&outFields=name&returnGeometry=false"));
        return [.. query.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("name").GetString())];
    }
}
