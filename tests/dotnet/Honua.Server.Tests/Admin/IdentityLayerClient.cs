// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace Honua.Server.Tests.Admin;

public enum IdentityLayerStorage
{
    EditableCopy,
    ManagedStore,
}

internal sealed record IdentityLayer(int LayerId, string FeatureServer, string IdField)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

// Reads and writes one published layer on every protocol and reports the public id each one returns.
internal sealed class IdentityLayerClient(HttpClient client, IdentityLayer layer)
{
    public int LayerId => layer.LayerId;

    public string FeatureServer => layer.FeatureServer;

    public string IdField => layer.IdField;

    public IReadOnlyList<string> Warnings => layer.Warnings;

    private string OgcItems => $"/ogc/features/collections/{layer.LayerId}/items";

    public async Task<long> AddThroughApplyEditsAsync(string name, string? extraAttributes)
    {
        using var document = await PostFormAsync("applyEdits", ("adds",
            "[{\"attributes\":{\"name\":\"" + name + "\"" + extraAttributes + "},\"geometry\":{\"x\":2,\"y\":2}}]"));
        return ReadAddedObjectId(document);
    }

    public async Task<long> AddThroughAddFeaturesAsync(string name)
    {
        using var document = await PostFormAsync("addFeatures", ("features",
            "[{\"attributes\":{\"name\":\"" + name + "\"},\"geometry\":{\"x\":2,\"y\":2}}]"));
        return ReadAddedObjectId(document);
    }

    public async Task<long> AddThroughOgcAsync(string feature)
    {
        using var body = new StringContent(feature, Encoding.UTF8, "application/geo+json");
        using var response = await client.PostAsync(OgcItems, body);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        var location = response.Headers.Location!.ToString();
        var id = long.Parse(location[(location.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.GetProperty("id").GetInt64().Should().Be(id, "the response body and Location name the same feature");
        return id;
    }

    public async Task<long> AddThroughODataAsync(string entity)
    {
        using var body = new StringContent(entity, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"/odata/Layers({layer.LayerId})/Features", body);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        using var document = JsonDocument.Parse(payload);
        var objectId = document.RootElement.GetProperty("ObjectId").GetInt64();
        ReadODataPublicId(document.RootElement, objectId).Should().Be(objectId, payload);
        return objectId;
    }

    public async Task<IReadOnlyList<long>> ReadIdsOnlyAsync()
    {
        using var response = await client.GetAsync($"{layer.FeatureServer}/query?f=json&where=1%3D1&returnIdsOnly=true");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(payload);
        document.RootElement.GetProperty("objectIdFieldName").GetString().Should().Be(layer.IdField);
        return document.RootElement.GetProperty("objectIds").EnumerateArray().Select(static id => id.GetInt64()).ToArray();
    }

    public async Task<long> ReadPublicIdByNameAsync(string name)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync(
            $"{layer.FeatureServer}/query?f=json&where=name%3D%27{name}%27&outFields=*&returnGeometry=false"));
        return document.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle(name).Subject
            .GetProperty("attributes").GetProperty(layer.IdField).GetInt64();
    }

    public async Task<(long Id, string Name)> ReadOgcItemAsync(long id)
    {
        using var response = await client.GetAsync($"{OgcItems}/{id}?f=json");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var properties = document.RootElement.GetProperty("properties");
        if (layer.IdField != "objectid")
        {
            properties.GetProperty(layer.IdField).GetInt64().Should().Be(id, payload);
        }

        return (document.RootElement.GetProperty("id").GetInt64(), properties.GetProperty("name").GetString()!);
    }

    public async Task<long> ReadODataPublicIdByNameAsync(string name)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync(
            $"/odata/Features({layer.LayerId})?$filter=name%20eq%20%27{name}%27"));
        var entity = document.RootElement.GetProperty("value").EnumerateArray().Should().ContainSingle(name).Subject;
        var objectId = entity.GetProperty("ObjectId").GetInt64();
        return ReadODataPublicId(entity, objectId);
    }

    public async Task<(long Max, int Count)> ReadMaxAndCountOfPublicIdAsync()
    {
        var statistics = Uri.EscapeDataString(
            $$"""[{"statisticType":"max","onStatisticField":"{{layer.IdField}}","outStatisticFieldName":"mx"},{"statisticType":"count","onStatisticField":"{{layer.IdField}}","outStatisticFieldName":"n"}]""");
        using var document = JsonDocument.Parse(await client.GetStringAsync(
            $"{layer.FeatureServer}/query?f=json&where=1%3D1&outStatistics={statistics}"));
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        return (attributes.GetProperty("mx").GetInt64(), attributes.GetProperty("n").GetInt32());
    }

    public Task ApplyEditAsync(string kind, string edits)
        => EditAsync("applyEdits", (kind, edits), kind == "deletes" ? "deleteResults" : "updateResults");

    public Task UpdateFeaturesAsync(string features)
        => EditAsync("updateFeatures", ("features", features), "updateResults");

    public Task UpdateThroughApplyEditsAsync(string features)
        => EditAsync("applyEdits", ("updates", features), "updateResults");

    public Task DeleteFeaturesAsync(long id)
        => EditAsync("deleteFeatures", ("objectIds", id.ToString(CultureInfo.InvariantCulture)), "deleteResults");

    public async Task<HttpStatusCode> DeleteOgcItemAsync(long id)
    {
        using var response = await client.DeleteAsync($"{OgcItems}/{id}");
        return response.StatusCode;
    }

    // An editable copy names its public id after the source key; the managed store's public id is the entity key itself.
    private long ReadODataPublicId(JsonElement entity, long objectId)
        => layer.IdField == "objectid"
            ? objectId
            : entity.GetProperty(layer.IdField).ValueKind == JsonValueKind.Number ? entity.GetProperty(layer.IdField).GetInt64() : -1;

    private async Task EditAsync(string operation, (string Name, string Value) edits, string resultsName)
    {
        using var document = await PostFormAsync(operation, edits);
        var result = document.RootElement.GetProperty(resultsName).EnumerateArray().Should().ContainSingle().Subject;
        result.GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
    }

    private async Task<JsonDocument> PostFormAsync(string operation, (string Name, string Value) edits)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            [edits.Name] = edits.Value
        });
        using var response = await client.PostAsync($"{layer.FeatureServer}/{operation}", form);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        return JsonDocument.Parse(payload);
    }

    private static long ReadAddedObjectId(JsonDocument document)
    {
        var result = document.RootElement.GetProperty("addResults").EnumerateArray().Should().ContainSingle().Subject;
        result.GetProperty("success").GetBoolean().Should().BeTrue(document.RootElement.GetRawText());
        return result.GetProperty("objectId").GetInt64();
    }
}
