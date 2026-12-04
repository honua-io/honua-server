// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string FirstVintage = "name,a,b,longitude,latitude\nAlpha,1,2,0.5,0.5\nBravo,3,4,1,1\n";

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ReplaceImport_DroppingPublishedColumn_IsRefusedAndLayerKeepsServing()
    {
        var tableName = await ImportAndPublishFirstVintageAsync();

        var (status, payload) = await UploadVintageAsync(tableName, "name,a,c,longitude,latitude\nAlpha,1,9,0.5,0.5\n");

        await AssertPublishedLayerReadsAsync(expectedCount: 2);
        var result = status == HttpStatusCode.OK ? JsonSerializer.Deserialize<ImportResult>(payload, _jsonOptions) : null;
        result.Should().NotBeNull(payload);
        result!.Success.Should().BeFalse(payload);
        result.ErrorMessage.Should().Contain("field 'b' is missing").And.Contain($"Vintage {_serviceName}");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ReplaceImport_KeepingPublishedColumnsOverWiderArea_ServesNewRowsAndExtent()
    {
        var tableName = await ImportAndPublishFirstVintageAsync();
        var idsBefore = await ReadObjectIdsByNameAsync();

        var (status, payload) = await UploadVintageAsync(
            tableName, "name,a,b,c,longitude,latitude\nBravo,3,4,5,20,20\nAlpha,1,2,6,10,10\n");

        status.Should().Be(HttpStatusCode.OK, payload);
        JsonSerializer.Deserialize<ImportResult>(payload, _jsonOptions)!.Success.Should().BeTrue(payload);
        await AssertPublishedLayerReadsAsync(expectedCount: 2);
        await AssertFeatureServerExtentAsync(10, 10, 20, 20, 1e-6);
        (await ReadObjectIdsByNameAsync()).Should().NotBeEquivalentTo(idsBefore,
            "a replace re-import renumbers object ids in file order");
    }

    private async Task<string> ImportAndPublishFirstVintageAsync()
    {
        await UseServerFeatureStoreConnectionWithImportsAsync();
        var tableName = $"vintage_{Guid.NewGuid():N}";
        var (status, payload) = await UploadVintageAsync(tableName, FirstVintage);
        status.Should().Be(HttpStatusCode.OK, payload);
        var imported = JsonSerializer.Deserialize<ImportResult>(payload, _jsonOptions)!;
        imported.Success.Should().BeTrue(payload);
        _importedTableSchema = imported.Schema;
        _importedTableName = imported.PhysicalTableName;
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema!,
            Table = imported.PhysicalTableName!,
            LayerName = $"Vintage {_serviceName}",
            ServiceName = _serviceName,
            GeometryColumn = "geometry",
            PrimaryKey = "id",
            Fields = ["id", "name", "a", "b"],
            Enabled = true
        }, _connectionName));
        return tableName;
    }

    private async Task UseServerFeatureStoreConnectionWithImportsAsync()
    {
        await InstallImportFunctionsAsync();
        await UseServerFeatureStoreConnectionAsync();
    }

    private async Task<(HttpStatusCode Status, string Payload)> UploadVintageAsync(string tableName, string csv)
    {
        using var file = new StringContent(csv);
        using var table = new StringContent(tableName);
        using var targetSrid = new StringContent("4326");
        using var sourceSrid = new StringContent("4326");
        using var loadMode = new StringContent("Replace");
        using var overwrite = new StringContent("true");
        using var upload = new MultipartFormDataContent();
        upload.Add(file, "File", "vintage.csv");
        upload.Add(table, "TableName");
        upload.Add(targetSrid, "TargetSrid");
        upload.Add(sourceSrid, "SourceSrid");
        upload.Add(loadMode, "LoadMode");
        upload.Add(overwrite, "OverwriteExisting");
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task AssertPublishedLayerReadsAsync(int expectedCount)
    {
        using var featureServer = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outFields=*&returnGeometry=false");
        var featureServerPayload = await featureServer.Content.ReadAsStringAsync();
        featureServer.StatusCode.Should().Be(HttpStatusCode.OK, featureServerPayload);
        using (var document = JsonDocument.Parse(featureServerPayload))
        {
            document.RootElement.GetProperty("features").GetArrayLength().Should().Be(expectedCount, featureServerPayload);
        }

        using var ogc = await _client.GetAsync($"/ogc/features/collections/{_layerId}/items?f=json");
        var ogcPayload = await ogc.Content.ReadAsStringAsync();
        ogc.StatusCode.Should().Be(HttpStatusCode.OK, ogcPayload);
    }

    private async Task<Dictionary<string, long>> ReadObjectIdsByNameAsync()
    {
        using var document = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outFields=id,name&returnGeometry=false"));
        return document.RootElement.GetProperty("features").EnumerateArray().ToDictionary(
            feature => feature.GetProperty("attributes").GetProperty("name").GetString()!,
            feature => feature.GetProperty("attributes").GetProperty("id").GetInt64());
    }
}
