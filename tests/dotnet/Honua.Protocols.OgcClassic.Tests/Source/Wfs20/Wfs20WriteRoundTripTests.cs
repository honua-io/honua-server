// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20WriteRoundTripTests(EditableLayerRoundTrip roundTrip)
    : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private readonly HttpClient _client = roundTrip.Host.CreateAdminClient();
    private readonly PublishedEditableLayer _layer = roundTrip.Layer;

    public void Dispose() => _client.Dispose();

    private string LocalTypeName => EditableLayerRoundTrip.LayerName.Replace(' ', '_');

    private string TypeName => $"{_layer.ServiceName}:{LocalTypeName}";

    private string Namespace => $"http://honua.io/wfs/{_layer.ServiceName}";

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /wfs")]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_InsertUpdateDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var geometryProperty = await GeometryPropertyAsync();
        var inserted = await TransactAsync($$"""
            <wfs:Insert><rt:{{LocalTypeName}}>
              <rt:name>added</rt:name>
              <rt:{{geometryProperty}}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>21.31 -157.81</gml:pos></gml:Point></rt:{{geometryProperty}}>
            </rt:{{LocalTypeName}}></wfs:Insert>
            """, "totalInserted");
        var resourceId = Regex.Match(inserted, "rid=\"(?<rid>[^\"]+)\"", RegexOptions.CultureInvariant).Groups["rid"].Value;
        resourceId.Should().NotBeEmpty(inserted);
        (await ReadNamesAsync(resourceId)).Should().Equal("added");

        await TransactAsync($$"""
            <wfs:Update typeName="rt:{{LocalTypeName}}">
              <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>updated</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{{resourceId}}" /></fes:Filter>
            </wfs:Update>
            """, "totalUpdated");
        (await ReadNamesAsync(resourceId)).Should().Equal("updated");

        await TransactAsync($$"""
            <wfs:Delete typeName="rt:{{LocalTypeName}}">
              <fes:Filter><fes:ResourceId rid="{{resourceId}}" /></fes:Filter>
            </wfs:Delete>
            """, "totalDeleted");
        (await ReadNamesAsync(resourceId)).Should().BeEmpty();

        var objectId = long.Parse(resourceId[(resourceId.LastIndexOf('.') + 1)..], CultureInfo.InvariantCulture);
        var outbox = await roundTrip.ReadOutboxAsync(objectId);
        outbox.Select(row => row.Operation).Should().Equal("create", "update", "delete");
        outbox.Should().OnlyContain(row => row.LayerId == _layer.CatalogLayerId && row.JoinedChangeLogLayerId == _layer.CatalogLayerId);
    }

    private async Task<string> GeometryPropertyAsync()
    {
        var schema = await GetAsync($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={TypeName}");
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        return XDocument.Parse(schema).Descendants(xsd + "element")
            .Single(element => ((string?)element.Attribute("type"))?.StartsWith("gml:", StringComparison.Ordinal) == true)
            .Attribute("name")!.Value;
    }

    private async Task<string> TransactAsync(string action, string summaryCount)
    {
        var transaction = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:rt="{{Namespace}}">{{action}}</wfs:Transaction>
            """;
        using var content = new StringContent(transaction, Encoding.UTF8, "application/xml");
        using var response = await _client.PostAsync("/wfs", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain($"<wfs:{summaryCount}>1</wfs:{summaryCount}>");
        return body;
    }

    private async Task<string[]> ReadNamesAsync(string resourceId)
    {
        var features = await GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}&RESOURCEID={Uri.EscapeDataString(resourceId)}");
        XNamespace layer = Namespace;
        return [.. XDocument.Parse(features).Descendants(layer + "name").Select(name => name.Value)];
    }

    private async Task<string> GetAsync(string url)
    {
        using var response = await _client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
