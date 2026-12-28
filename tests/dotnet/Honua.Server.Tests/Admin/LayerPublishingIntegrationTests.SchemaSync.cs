// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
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

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    public async Task SchemaSync_AfterSourceColumnRenamed_NamesTheNewColumnAndAddsItOnRequest()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Source column rename")));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} RENAME COLUMN population TO residents;");
        var syncPath = $"/api/v1/admin/metadata/layers/{_layerId}/sync-schema";

        using var sync = await _client.PostAsync(syncPath, content: null);

        var syncBody = await sync.Content.ReadAsStringAsync();
        sync.StatusCode.Should().Be(HttpStatusCode.OK, syncBody);
        using (var synced = JsonDocument.Parse(syncBody))
        {
            var data = synced.RootElement.GetProperty("data");
            Names(data.GetProperty("removedFields")).Should().Equal("population");
            Names(data.GetProperty("unpublishedSourceColumns")).Should().Equal("residents");
        }

        using var refusedBody = JsonBody("""{"addFields":["population"]}""");
        using var refused = await _client.PostAsync(syncPath, refusedBody);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());

        using var addRequestBody = JsonBody("""{"addFields":["residents"]}""");
        using var add = await _client.PostAsync(syncPath, addRequestBody);

        var addBody = await add.Content.ReadAsStringAsync();
        add.StatusCode.Should().Be(HttpStatusCode.OK, addBody);
        using var added = JsonDocument.Parse(addBody);
        var addData = added.RootElement.GetProperty("data");
        Names(addData.GetProperty("addedFields")).Should().Equal("residents");
        Names(addData.GetProperty("unpublishedSourceColumns")).Should().BeEmpty();
        (await PublishedFieldTypesAsync())["residents"].Should().Be("esriFieldTypeInteger");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    public async Task RefreshAndSchemaSync_NonSpatialPublishedTable_SucceedsWithout404()
    {
        var tableName = await PublishNonSpatialTableAsync();

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());

        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{tableName} ALTER COLUMN score TYPE text USING score::text;");
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{tableName} ADD COLUMN note text;");

        using var sync = await _client.PostAsync($"/api/v1/admin/metadata/layers/{_layerId}/sync-schema", content: null);
        var syncBody = await sync.Content.ReadAsStringAsync();
        sync.StatusCode.Should().Be(HttpStatusCode.OK, syncBody);
        using var document = JsonDocument.Parse(syncBody);
        var data = document.RootElement.GetProperty("data");
        Names(data.GetProperty("updatedFields")).Should().Equal("score");
        Names(data.GetProperty("unpublishedSourceColumns")).Should().Equal("note");
        (await PublishedFieldTypesAsync())["score"].Should().Be("esriFieldTypeString");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Refresh_AfterIntegerColumnWidenedToBigInt_UpdatesPublishedTypeAndFiltersBigInt()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("BigInt widening")));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN population TYPE bigint;");
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"UPDATE public.{_tableName} SET population = 5000000000 WHERE name = 'Test Feature';");

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());

        (await PublishedFieldTypesAsync())["population"].Should().Be("esriFieldTypeBigInteger");
        using var query = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/0/query?where=population%20%3E%203000000000&outFields=name,population&f=json");
        var queryBody = await query.Content.ReadAsStringAsync();
        query.StatusCode.Should().Be(HttpStatusCode.OK, queryBody);
        using var doc = JsonDocument.Parse(queryBody);
        doc.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        doc.RootElement.GetProperty("features")[0].GetProperty("attributes").GetProperty("population").GetInt64()
            .Should().Be(5000000000L);
    }

    private async Task<string> PublishNonSpatialTableAsync()
    {
        var tableName = $"non_spatial_{Guid.NewGuid():N}"[..24];
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"CREATE TABLE public.{tableName} (id integer PRIMARY KEY, label text NOT NULL, score integer);");
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"INSERT INTO public.{tableName} (id, label, score) VALUES (1, 'alpha', 10), (2, 'beta', 20);");

        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = tableName,
            LayerName = $"Table {tableName}",
            Description = "Non-spatial table refresh and schema sync",
            PrimaryKey = "id",
            Fields = ["id", "label", "score"],
            ServiceName = _serviceName,
            Enabled = true
        });
        TrackPublishedLayer(published);
        return tableName;
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static IEnumerable<string?> Names(JsonElement array, string? property = null)
        => array.EnumerateArray().Select(item => property is null ? item.GetString() : item.GetProperty(property).GetString());
}
