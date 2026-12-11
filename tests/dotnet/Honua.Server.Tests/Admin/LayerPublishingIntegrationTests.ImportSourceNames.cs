// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
}
