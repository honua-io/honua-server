// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task SchemaSync_AfterSourceColumnTypeChanged_RewritesFieldsAndNamesTheChangedField()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Source schema sync")));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN population TYPE text USING population::text;");

        using var sync = await _client.PostAsync($"/api/v1/admin/metadata/layers/{_layerId}/sync-schema", content: null);

        var body = await sync.Content.ReadAsStringAsync();
        sync.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var data = document.RootElement.GetProperty("data");
        Names(data.GetProperty("updatedFields")).Should().Equal("population");
        Names(data.GetProperty("addedFields")).Should().BeEmpty();
        Names(data.GetProperty("removedFields")).Should().BeEmpty();
        Names(data.GetProperty("fields"), "name").Should().Contain(["name", "population"]);
        (await PublishedFieldTypesAsync())["population"].Should().Be("esriFieldTypeString");
    }

    private static IEnumerable<string?> Names(JsonElement array, string? property = null)
        => array.EnumerateArray().Select(item => property is null ? item.GetString() : item.GetProperty(property).GetString());
}
