// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string TwoNamedPoints = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"base-1","pop":1}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.7,21.4]},"properties":{"name":"base-2","pop":2}}]}
        """;

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ReplaceImport_DifferentTargetCrsUnderPublishedLayer_IsRefusedAndLayerKeepsServing()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);

        var replaced = await UploadImportAsync(new ImportUpload(tableName, TwoNamedPoints, "next.geojson")
        {
            TargetSrid = "3857",
            Replace = true
        });

        replaced.Success.Should().BeFalse();
        replaced.ErrorMessage.Should().Contain("EPSG:3857").And.Contain("EPSG:4326").And.Contain("'Imported attributes'");
        using var rows = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&geometry=-158,21,-157,22&geometryType=esriGeometryEnvelope&inSR=4326&returnCountOnly=true"));
        rows.RootElement.GetProperty("count").GetInt32().Should().Be(2);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task ReplaceImport_DifferentTargetCrsUnderLayerPublishedFromGeometryFamily_IsRefused()
    {
        const string pointsAndLines = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"stop"}},
              {"type":"Feature","geometry":{"type":"LineString","coordinates":[[-157.8,21.3],[-157.7,21.4]]},"properties":{"name":"route"}}]}
            """;
        var imported = await ImportIntoSecureConnectionAsync(pointsAndLines, "mixed.geojson");
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema,
            Table = imported.PhysicalTableName,
            LayerName = "Stops",
            GeometryColumn = "geometry",
            GeometryType = "Point",
            PrimaryKey = "id",
            Fields = ["id", "name"],
            ServiceName = _serviceName,
            Enabled = true
        }));

        var replaced = await UploadImportAsync(new ImportUpload(imported.TableName, pointsAndLines, "next.geojson")
        {
            TargetSrid = "3857",
            Replace = true
        });

        replaced.Success.Should().BeFalse();
        replaced.ErrorMessage.Should().Contain("layer 'Stops'").And.Contain("EPSG:4326").And.Contain("EPSG:3857");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task ReplaceImport_DroppingFieldOfLayerPublishedFromGeometryFamily_IsRefused()
    {
        const string pointsAndLines = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"stop"}},
              {"type":"Feature","geometry":{"type":"LineString","coordinates":[[-157.8,21.3],[-157.7,21.4]]},"properties":{"name":"route"}}]}
            """;
        var imported = await ImportIntoSecureConnectionAsync(pointsAndLines, "mixed.geojson");
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema,
            Table = imported.PhysicalTableName,
            LayerName = "Stops",
            GeometryColumn = "geometry",
            GeometryType = "Point",
            PrimaryKey = "id",
            Fields = ["id", "name"],
            ServiceName = _serviceName,
            Enabled = true
        }));

        var replaced = await UploadImportAsync(new ImportUpload(
            imported.TableName, pointsAndLines.Replace("\"name\"", "\"label\"", StringComparison.Ordinal), "next.geojson")
        {
            Replace = true
        });

        replaced.Success.Should().BeFalse();
        replaced.ErrorMessage.Should().Contain("layer 'Stops'").And.Contain("field 'name' is missing");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task AppendImport_ColumnNewInAppendedFile_IsPublishedOnBoundLayer()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        const string withZone = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.6,21.5]},"properties":{"name":"new-1","pop":3,"zone":"R-5"}}]}
            """;

        var appended = await UploadImportAsync(tableName, withZone, "next.geojson");

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        using var metadata = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        metadata.RootElement.GetProperty("fields").EnumerateArray()
            .Select(field => field.GetProperty("name").GetString()).Should().Contain("zone");
        using var zoned = JsonDocument.Parse(await ReadFeatureServerAsync("zone = 'R-5'", "id ASC"));
        zoned.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("attributes").GetProperty("name").GetString().Should().Be("new-1");
    }
}
