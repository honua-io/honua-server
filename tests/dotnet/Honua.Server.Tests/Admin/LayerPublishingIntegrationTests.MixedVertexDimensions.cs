// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string MixedZRing = "[[-157.5,21.3],[-157.5,21.4,5],[-157.4,21.4],[-157.4,21.3,7],[-157.5,21.3]]";

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.ApplyEdits)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task EditRingMixingVerticesWithAndWithoutZ_FeatureServerAndOgc_RefuseWithOneMessage()
    {
        var table = $"mixed_z_{Guid.NewGuid():N}";
        try
        {
            await CreateSquareTableAsync(table, 4326);
            TrackPublishedLayer(await PublishLayerAsync(EditableSquareLayerRequest(table)));

            await AssertApplyEditsRefusesMixedZAsync();
            await AssertOgcCreateRefusesMixedZAsync();

            using var count = await GetJsonAsync(FeatureServerQuery(_layerIndex!.Value, "where=1%3D1&returnCountOnly=true"));
            count.RootElement.GetProperty("count").GetInt32().Should().Be(1);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private async Task AssertApplyEditsRefusesMixedZAsync()
    {
        using var edit = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["adds"] = """[{"attributes":{"id":2,"name":"mixed"},"geometry":{"rings":[""" + MixedZRing + """],"spatialReference":{"wkid":4326}}}]"""
        });
        using var edited = await _client.PostAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/applyEdits", edit);
        var payload = await edited.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(payload);
        result.RootElement.TryGetProperty("addResults", out var addResults).Should().BeTrue(payload);
        addResults[0].GetProperty("success").GetBoolean().Should().BeFalse(payload);
        addResults[0].GetProperty("error").GetProperty("description").GetString().Should().Contain(VertexDimensions.MixedZMessage);
    }

    private async Task AssertOgcCreateRefusesMixedZAsync()
    {
        var body = """{"type":"Feature","geometry":{"type":"Polygon","coordinates":[""" + MixedZRing + """]},"properties":{"id":3,"name":"mixed"}}""";
        using var content = new StringContent(body, Encoding.UTF8, "application/geo+json");
        using var created = await _client.PostAsync($"/ogc/features/collections/{_layerId}/items", content);
        var payload = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
        payload.Should().Contain(VertexDimensions.MixedZMessage);
    }

    private PublishLayerRequest EditableSquareLayerRequest(string table) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = "Mixed z",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "MultiPolygon",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true,
        StorageMode = "managed",
        Capabilities = ["Query", "Create", "Update", "Delete"]
    };

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task ImportGeoJsonRingMixingVerticesWithAndWithoutZ_SkipsThatFeatureWithAWarning()
    {
        await InstallImportFunctionsAsync();
        var source = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Polygon","coordinates":["""
            + MixedZRing
            + """]},"properties":{"name":"mixed"}},{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"flat"}}]}""";
        using var file = new StringContent(source);
        using var tableName = new StringContent($"mixed_z_{Guid.NewGuid():N}");
        using var targetSrid = new StringContent("4326");
        using var upload = new MultipartFormDataContent();
        upload.Add(file, "File", "mixed-z.geojson");
        upload.Add(tableName, "TableName");
        upload.Add(targetSrid, "TargetSrid");
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        var imported = JsonSerializer.Deserialize<ImportResult>(payload, _jsonOptions)!;
        _importedTableSchema = imported.Schema;
        _importedTableName = imported.PhysicalTableName;

        imported.Success.Should().BeTrue(payload);
        imported.Warnings.Should().NotBeEmpty(payload);
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM \"{imported.Schema}\".\"{imported.PhysicalTableName}\"";
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }
}
