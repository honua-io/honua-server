// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishSourceTable_ColumnNamesThatAreNotIdentifiers_AreReadFilteredAndSorted()
    {
        var layer = await PublishCensusColumnsLayerAsync(CensusLayerRequest());

        using var metadata = await GetJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        var aliases = metadata.RootElement.GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("name").GetString()!, field => field.GetProperty("alias").GetString());
        aliases.Should().Contain("Zip_Code", "Zip Code").And.Contain("_2020_pop", "2020_pop").And.Contain("pop_density", "pop-density");

        await AssertCensusColumnsAreFilteredAndSortedAsync(layer);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishEditableCopy_ColumnNamesThatAreNotIdentifiers_AreReadFilteredAndSorted()
    {
        var request = JsonSerializer.SerializeToNode(CensusLayerRequest(), _jsonOptions)!;
        request["createEditableCopy"] = true;

        var layer = await PublishCensusColumnsLayerAsync(request.Deserialize<PublishLayerRequest>(_jsonOptions)!);

        await AssertCensusColumnsAreFilteredAndSortedAsync(layer);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    public async Task RefreshSnapshot_ColumnNamesThatAreNotIdentifiers_KeepThePublishedFieldNames()
    {
        var layer = await PublishCensusColumnsLayerAsync(CensusLayerRequest());
        string[] publishedNames = ["Zip_Code", "_2020_pop", "pop_density"];
        (await GetSnapshotAttributeNamesAsync(layer.StorageLayerId)).Should().Contain(publishedNames).And.NotContain("Zip Code");

        using var refresh = await _client.PostAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}/features/refresh", content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());

        (await GetSnapshotAttributeNamesAsync(layer.StorageLayerId)).Should().Contain(publishedNames).And.NotContain("Zip Code");
    }

    [IntegrationTheory]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [InlineData("name", "Test Feature")]
    [InlineData("NAME", "the other column")]
    public async Task RefreshSnapshot_SourceColumnsDifferOnlyByCase_CopiesThePublishedColumn(string published, string value)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} ADD COLUMN "NAME" TEXT;
            UPDATE public.{_tableName} SET "NAME" = 'the other column';
            """);
        var layer = await PublishLayerAsync(CensusLayerRequest(["id", published]));
        TrackPublishedLayer(layer);

        using var refresh = await _client.PostAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}/features/refresh", content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());

        (await GetSnapshotAttributeNamesAsync(layer.StorageLayerId)).Should().BeEquivalentTo(["id", published]);
        (await CountSnapshotRowsAsync(layer.StorageLayerId, published, value)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    public async Task SyncSchema_AddsAColumnDifferingOnlyByCaseFromAPublishedOne_RefusesIt()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""ALTER TABLE public.{_tableName} ADD COLUMN "NAME" TEXT;""");
        var layer = await PublishLayerAsync(CensusLayerRequest(["id", "name"]));
        TrackPublishedLayer(layer);
        var syncPath = $"/api/v1/admin/metadata/layers/{layer.StorageLayerId}/sync-schema";

        using var publishedColumn = JsonBody("""{"addFields":["name"]}""");
        using var accepted = await _client.PostAsync(syncPath, publishedColumn);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());

        using var otherColumn = JsonBody("""{"addFields":["name","NAME"]}""");
        using var refused = await _client.PostAsync(syncPath, otherColumn);
        var body = await refused.Content.ReadAsStringAsync();
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("cannot add").And.Contain("NAME");
    }

    private async Task<long> CountSnapshotRowsAsync(int layerId, string field, string value)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId AND attributes->>@field = @value;";
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("field", field);
        command.Parameters.AddWithValue("value", value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed record CensusQuery(string Path, string ValuesMember);

    private PublishLayerRequest CensusLayerRequest(IReadOnlyList<string>? fields = null) => new()
    {
        Fields = fields ?? [],
        Schema = _schema,
        Table = _tableName,
        LayerName = "Census columns",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = "id",
        Enabled = true
    };

    private async Task<PublishedLayerSummary> PublishCensusColumnsLayerAsync(PublishLayerRequest request)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName}
                ADD COLUMN "Zip Code" TEXT,
                ADD COLUMN "2020_pop" INTEGER,
                ADD COLUMN "pop-density" DOUBLE PRECISION;
            UPDATE public.{_tableName} SET "Zip Code" = '96813', "2020_pop" = 500, "pop-density" = 1.5;
            INSERT INTO public.{_tableName} (name, population, geom, "Zip Code", "2020_pop", "pop-density")
            VALUES ('Second', 2, ST_SetSRID(ST_Point(2, 2), 4326), '96815', 900, 3.25),
                   ('Third', 3, ST_SetSRID(ST_Point(3, 3), 4326), '96701', 700, 2.5);
            """);
        var layer = await PublishLayerAsync(request);
        TrackPublishedLayer(layer);
        return layer;
    }

    private async Task AssertCensusColumnsAreFilteredAndSortedAsync(PublishedLayerSummary layer)
    {
        var rows = await GetCensusRowsAsync(new CensusQuery(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json"
                + "&where=Zip_Code%20IN%20('96813','96815')&outFields=Zip_Code,_2020_pop,pop_density&orderByFields=_2020_pop%20DESC",
            "attributes"));
        rows.Should().Equal(("96815", 900, 3.25), ("96813", 500, 1.5));

        var properties = await GetCensusRowsAsync(new CensusQuery(
            $"/ogc/features/collections/{layer.StorageLayerId}/items?f=json"
                + "&filter-lang=cql2-text&filter=pop_density%20%3E%202&sortby=-_2020_pop",
            "properties"));
        properties.Should().Equal(("96815", 900, 3.25), ("96701", 700, 2.5));
    }

    private async Task<List<string>> GetSnapshotAttributeNamesAsync(int layerId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT jsonb_object_keys(attributes) FROM features WHERE layer_id = @layerId;";
        command.Parameters.AddWithValue("layerId", layerId);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task<(string?, int, double)[]> GetCensusRowsAsync(CensusQuery query)
    {
        using var document = await GetJsonAsync(query.Path);
        return document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty(query.ValuesMember))
            .Select(values => (values.GetProperty("Zip_Code").GetString(),
                values.GetProperty("_2020_pop").GetInt32(), values.GetProperty("pop_density").GetDouble()))
            .ToArray();
    }

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(payload);
        return document;
    }
}
