// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    // A WFS client takes its type names from GetCapabilities. The advertised
    // type of an editable layer must accept the Transaction that the other protocols accept.
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin, TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_IntoManagedStore_AcceptsWfsTransactionThroughTheAdvertisedType()
    {
        await UseServerFeatureStoreConnectionAsync();
        var publishedLayer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            ServiceName = _serviceName,
            Enabled = true,
            StorageMode = "managed",
            Capabilities = ["Query", "Create", "Update", "Delete"]
        });
        _layerId = publishedLayer.StorageLayerId;

        var typeName = await GetAdvertisedWfsTypeNameAsync(_layerId.Value);

        var inserted = await PostWfsTransactionAsync(typeName,
            $"<wfs:Insert><{typeName}>{WfsProperty(typeName, "name", "Wfs Feature")}</{typeName}></wfs:Insert>");
        inserted.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        (await GetManagedStoreRowCountAsync(_layerId.Value)).Should().Be(2);

        var deleted = await PostWfsTransactionAsync(typeName,
            $"<wfs:Delete typeName=\"{typeName}\"><fes:Filter><fes:PropertyIsEqualTo>" +
            "<fes:ValueReference>name</fes:ValueReference><fes:Literal>Wfs Feature</fes:Literal>" +
            "</fes:PropertyIsEqualTo></fes:Filter></wfs:Delete>");
        deleted.Should().Contain("<wfs:totalDeleted>1</wfs:totalDeleted>");
        (await GetManagedStoreRowCountAsync(_layerId.Value)).Should().Be(1);
    }

    private async Task<string> GetAdvertisedWfsTypeNameAsync(int layerId)
    {
        var response = await _client.GetAsync("/wfs?service=WFS&version=2.0.0&request=GetCapabilities");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"response: {payload}");

        var title = await GetCollectionTitleAsync(layerId);
        return XDocument.Parse(payload)
            .Descendants()
            .Where(static element => element.Name.LocalName == "FeatureType")
            .Where(featureType => featureType.Elements().Any(child => child.Name.LocalName == "Title" && child.Value == title))
            .Select(static featureType => featureType.Elements().First(static child => child.Name.LocalName == "Name").Value)
            .Should().ContainSingle($"capabilities: {payload}")
            .Which;
    }

    private async Task<string> GetCollectionTitleAsync(int layerId)
    {
        using var collection = JsonDocument.Parse(await _client.GetStringAsync($"/ogc/features/collections/{layerId}?f=json"));
        return collection.RootElement.GetProperty("title").GetString()!;
    }

    private static string WfsProperty(string typeName, string field, string value)
    {
        var prefix = ServicePrefix(typeName);
        return $"<{prefix}:{field}>{value}</{prefix}:{field}>";
    }

    private static string ServicePrefix(string typeName) => typeName[..typeName.IndexOf(':', StringComparison.Ordinal)];

    private async Task<string> PostWfsTransactionAsync(string typeName, string action)
    {
        var prefix = ServicePrefix(typeName);
        using var content = new StringContent(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" " +
            $"xmlns:{prefix}=\"http://honua.io/wfs/{prefix}\">" + action + "</wfs:Transaction>",
            Encoding.UTF8,
            "application/xml");
        var response = await _client.PostAsync("/wfs", content);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"response: {payload}");
        return payload;
    }
}
