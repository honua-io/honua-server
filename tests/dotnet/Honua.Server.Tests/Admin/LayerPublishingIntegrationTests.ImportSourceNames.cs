// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/queryables")]
    public async Task PublishImportedRenamedProperties_AliasAndQueryableTitleKeepSourceNames()
    {
        const string source = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"名前":"Alpha","has space":"one"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"名前":"Bravo","has space":"two"}}
            ]}
            """;
        await ImportAndPublishAttributesAsync(source, ["id", "__", "has_space"]);

        using var layer = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        var aliases = layer.RootElement.GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("name").GetString()!, field => field.GetProperty("alias").GetString());
        aliases.Should().Contain("__", "名前").And.Contain("has_space", "has space");

        var queryables = await _client.GetStringAsync($"/ogc/features/collections/{_layerId}/queryables");
        using var schema = JsonDocument.Parse(queryables);
        var properties = schema.RootElement.GetProperty("properties");
        properties.GetProperty("__").GetProperty("title").GetString().Should().Be("名前", queryables);
        properties.GetProperty("has_space").GetProperty("title").GetString().Should().Be("has space", queryables);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Import)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/queryables")]
    public async Task AppendImport_RenamedPropertyNewToPublishedTable_KeepsSourceNameAsAliasAndTitle()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        const string withSpacedProperty = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.6,21.5]},"properties":{"name":"new-1","pop":3,"land use":"R-5"}}]}
            """;

        var appended = await UploadImportAsync(tableName, withSpacedProperty, "next.geojson");

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        using var layer = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        var aliases = layer.RootElement.GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("name").GetString()!, field => field.GetProperty("alias").GetString());
        aliases.Should().Contain("land_use", "land use");

        var queryables = await _client.GetStringAsync($"/ogc/features/collections/{_layerId}/queryables");
        using var schema = JsonDocument.Parse(queryables);
        schema.RootElement.GetProperty("properties").GetProperty("land_use").GetProperty("title").GetString()
            .Should().Be("land use", queryables);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task SchemaSync_AddsRenamedImportedColumnOnRequest_KeepsSourceNameAsAlias()
    {
        const string source = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"Alpha","has space":"one"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"name":"Bravo","has space":"two"}}
            ]}
            """;
        await ImportAndPublishAttributesAsync(source, ["id", "name"]);

        using var addRequestBody = new StringContent("""{"addFields":["has_space"]}""", Encoding.UTF8, "application/json");
        using var add = await _client.PostAsync($"/api/v1/admin/metadata/layers/{_layerId}/sync-schema", addRequestBody);

        add.IsSuccessStatusCode.Should().BeTrue(await add.Content.ReadAsStringAsync());
        using var layer = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        layer.RootElement.GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("name").GetString()!, field => field.GetProperty("alias").GetString())
            .Should().Contain("has_space", "has space");
    }
}
