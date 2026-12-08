// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

// The public id of a layer in the managed store is the store's own key, on every protocol and for
// every feature, whether it was copied at publish or created afterwards.
public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData(IdentityLayerStorage.EditableCopy)]
    [InlineData(IdentityLayerStorage.ManagedStore)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Operation(Operations.Update)]
    [Operation(Operations.Delete)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4, TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("POST /wfs")]
    public async Task CreateFeature_OnEveryProtocol_IsAddressableByItsPublicId(IdentityLayerStorage storage)
    {
        var copy = await PublishIdentityLayerAsync(storage);
        var created = new Dictionary<string, long>
        {
            ["fs-apply"] = await copy.AddThroughApplyEditsAsync("fs-apply", extraAttributes: null),
            ["fs-add"] = await copy.AddThroughAddFeaturesAsync("fs-add"),
            ["ogc"] = await copy.AddThroughOgcAsync(OgcFeature("ogc")),
            ["odata"] = await copy.AddThroughODataAsync("""{"name":"odata"}""")
        };
        var typeName = await GetAdvertisedWfsTypeNameAsync(copy.LayerId);
        (await PostWfsTransactionAsync(typeName, $"<wfs:Insert><{typeName}>{WfsProperty(typeName, "name", "wfs")}</{typeName}></wfs:Insert>"))
            .Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        created["wfs"] = await copy.ReadPublicIdByNameAsync("wfs");

        var ids = await copy.ReadIdsOnlyAsync();
        ids.Should().HaveCount(created.Count + 1).And.OnlyHaveUniqueItems().And.Contain(created.Values);
        foreach (var (name, id) in created)
        {
            (await copy.ReadPublicIdByNameAsync(name)).Should().Be(id, name);
            (await copy.ReadOgcItemAsync(id)).Should().Be((id, name));
            (await copy.ReadODataPublicIdByNameAsync(name)).Should().Be(id, name);
        }

        (await copy.ReadMaxAndCountOfPublicIdAsync()).Should().Be((ids.Max(), ids.Count));
        await copy.ApplyEditAsync("updates", "[{\"attributes\":{\"" + copy.IdField + "\":" + created["ogc"].ToString(CultureInfo.InvariantCulture) + ",\"name\":\"ogc-renamed\"}}]");
        await copy.ApplyEditAsync("deletes", created["odata"].ToString(CultureInfo.InvariantCulture));
        (await copy.ReadPublicIdByNameAsync("ogc-renamed")).Should().Be(created["ogc"]);
        (await copy.ReadIdsOnlyAsync()).Should().NotContain(created["odata"]).And.HaveCount(created.Count);
    }

    [IntegrationTheory]
    [InlineData(IdentityLayerStorage.EditableCopy)]
    [InlineData(IdentityLayerStorage.ManagedStore)]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Operation(Operations.Delete)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task CreateFeature_WithAClientValueForTheKey_GetsAFreshKeyAndLeavesOtherFeaturesAlone(IdentityLayerStorage storage)
    {
        var copy = await PublishIdentityLayerAsync(storage);
        var seedId = (await copy.ReadIdsOnlyAsync()).Should().ContainSingle().Subject;
        var key = copy.IdField;

        var created = new Dictionary<string, long>
        {
            ["ogc-top"] = await copy.AddThroughOgcAsync(OgcFeature("ogc-top", topLevelId: seedId.ToString(CultureInfo.InvariantCulture))),
            ["ogc-prop"] = await copy.AddThroughOgcAsync(OgcFeature("ogc-prop", keyProperty: "\"" + key + "\":" + seedId.ToString(CultureInfo.InvariantCulture) + ",")),
            ["ogc-unused"] = await copy.AddThroughOgcAsync(OgcFeature("ogc-unused", topLevelId: "424242")),
            ["odata"] = await copy.AddThroughODataAsync($$"""{"{{key}}":{{seedId}},"name":"odata"}"""),
            ["fs"] = await copy.AddThroughApplyEditsAsync("fs", $$""","{{key}}":{{seedId}}""")
        };

        created.Values.Should().OnlyHaveUniqueItems().And.NotContain([seedId, 424242L]);
        foreach (var (name, id) in created)
        {
            (await copy.ReadOgcItemAsync(id)).Should().Be((id, name));
            (await copy.ReadPublicIdByNameAsync(name)).Should().Be(id, name);
        }

        (await copy.DeleteOgcItemAsync(created["ogc-top"])).Should().Be(HttpStatusCode.NoContent);
        (await copy.ReadOgcItemAsync(seedId)).Should().Be((seedId, "Test Feature"));
        (await copy.ReadIdsOnlyAsync()).Should().HaveCount(created.Count).And.Contain(seedId);
    }

    [IntegrationTheory]
    [InlineData("objectid")]
    [InlineData("attributes")]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PublishEditableCopy_WithASourceColumnNamedLikeAStoreColumn_KeepsItsValuesUnderAnotherName(string column)
    {
        var published = "source_" + column;
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} ADD COLUMN {column} integer;
            UPDATE public.{_tableName} SET {column} = 100;
            """);
        var copy = await PublishIdentityLayerAsync(IdentityLayerStorage.EditableCopy, extraField: column);
        copy.Warnings.Should().ContainSingle().Which.Should().Contain(column).And.Contain(published);

        using var metadata = JsonDocument.Parse(await _client.GetStringAsync($"{copy.FeatureServer}?f=json"));
        var renamed = metadata.RootElement.GetProperty("fields").EnumerateArray()
            .Single(field => field.GetProperty("name").GetString() == published);
        renamed.GetProperty("alias").GetString().Should().Be(column);

        using var byValue = JsonDocument.Parse(await _client.GetStringAsync(
            $"{copy.FeatureServer}/query?f=json&where={published}%3D100&outFields=*&returnGeometry=false"));
        var attributes = byValue.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject.GetProperty("attributes");
        attributes.GetProperty(published).GetInt64().Should().Be(100);
        var added = await copy.AddThroughApplyEditsAsync("added", ",\"" + published + "\":400");
        using var addedRow = JsonDocument.Parse(await _client.GetStringAsync(
            $"/ogc/features/collections/{copy.LayerId}/items/{added}?f=json"));
        addedRow.RootElement.GetProperty("properties").GetProperty(published).GetInt64().Should().Be(400);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Operation(Operations.Delete)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task EditableCopyWithStaleKeyAttributes_ServesEveryFeatureByItsStoreKey()
    {
        var copy = await PublishIdentityLayerAsync(IdentityLayerStorage.EditableCopy);
        var seedId = (await copy.ReadIdsOnlyAsync()).Should().ContainSingle().Subject;
        var later = await copy.AddThroughApplyEditsAsync("later", extraAttributes: null);
        var intruder = await copy.AddThroughApplyEditsAsync("intruder", extraAttributes: null);
        // An attribute document may hold its own value under the key name: the key itself, none, or another feature's key.
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            UPDATE "{_fixture.CurrentSchema}".features
            SET attributes = attributes || jsonb_build_object('id', CASE objectid WHEN {intruder} THEN {seedId} ELSE objectid END)
            WHERE layer_id = {copy.LayerId} AND objectid <> {later};
            """);

        (await copy.ReadIdsOnlyAsync()).Should().BeEquivalentTo([seedId, later, intruder]);
        (await copy.ReadOgcItemAsync(seedId)).Should().Be((seedId, "Test Feature"));
        (await copy.ReadOgcItemAsync(intruder)).Should().Be((intruder, "intruder"));
        (await copy.ReadODataPublicIdByNameAsync("intruder")).Should().Be(intruder);
        (await copy.ReadPublicIdByNameAsync("later")).Should().Be(later);
        (await copy.DeleteOgcItemAsync(seedId)).Should().Be(HttpStatusCode.NoContent);
        (await copy.ReadIdsOnlyAsync()).Should().BeEquivalentTo([later, intruder]);
    }

    private static string OgcFeature(string name, string? topLevelId = null, string keyProperty = "")
        => "{\"type\":\"Feature\"" + (topLevelId is null ? "" : ",\"id\":" + topLevelId)
            + ",\"geometry\":{\"type\":\"Point\",\"coordinates\":[3,3]},\"properties\":{" + keyProperty
            + "\"name\":\"" + name + "\"}}";

    private async Task<IdentityLayerClient> PublishIdentityLayerAsync(IdentityLayerStorage storage, string? extraField = null)
    {
        var editableCopy = storage == IdentityLayerStorage.EditableCopy;
        await UseServerFeatureStoreConnectionAsync();
        using var request = System.Net.Http.Json.JsonContent.Create(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Identity {_serviceName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = extraField is null ? _idNamePopulationFields : [.. _idNamePopulationFields, extraField],
            CreateEditableCopy = editableCopy,
            StorageMode = editableCopy ? null : "managed",
            Capabilities = editableCopy ? null : ["Query", "Create", "Update", "Delete"]
        }, options: _jsonOptions);
        using var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", request);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        using var document = JsonDocument.Parse(payload);
        var data = document.RootElement.GetProperty("data");
        _layerId = data.GetProperty("storageLayerId").GetInt32();
        _layerIndex = data.GetProperty("serviceLayerIndex").GetInt32();
        var warnings = data.TryGetProperty("warnings", out var reported) && reported.ValueKind == JsonValueKind.Array
            ? reported.EnumerateArray().Select(static warning => warning.GetString()!).ToArray()
            : [];
        return new IdentityLayerClient(_client, new IdentityLayer(
            _layerId.Value, $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}", editableCopy ? "id" : "objectid")
        {
            Warnings = warnings
        });
    }
}
