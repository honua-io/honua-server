// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

public sealed class OgcClassicReadableLayerNameTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
public sealed class OgcClassicReadableLayerNameTests : IClassFixture<OgcClassicReadableLayerNameTestsFixture>
{
    private const string WmsPath = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS";
    private const string WmtsPath = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS";
    private const string GetMapQuery =
        "?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=64&HEIGHT=64&CRS=EPSG:4326&STYLES=&FORMAT=image/png&LAYERS=";
    private const string GetTileQuery =
        "?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&LAYER=";
    private const string GetFeatureQuery = "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&COUNT=1&TYPENAMES=";
    private static readonly XNamespace WmsNamespace = "http://www.opengis.net/wms";
    private static readonly XNamespace WmtsNamespace = "http://www.opengis.net/wmts/1.0";
    private static readonly XNamespace OwsNamespace = "http://www.opengis.net/ows/1.1";
    private static readonly XNamespace WfsNamespace = "http://www.opengis.net/wfs/2.0";

    private readonly WebAppFixture _fixture;

    public OgcClassicReadableLayerNameTests(OgcClassicReadableLayerNameTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task WmsGetCapabilities_PublishedService_NamesLayersServiceColonLayer()
    {
        var capabilities = await GetXmlAsync($"{WmsPath}?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");

        var layerNames = capabilities.Descendants(WmsNamespace + "Layer")
            .Elements(WmsNamespace + "Name")
            .Select(static name => name.Value)
            .ToArray();
        layerNames.Should().Contain(WebAppFixture.TestOgcLayerName);
        layerNames.Should().NotContain(WebAppFixture.TestLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task WmsGetMap_ReadableLayerName_RendersPng()
    {
        var response = await _fixture.Client.GetAsync($"{WmsPath}{GetMapQuery}{WebAppFixture.TestOgcLayerName}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task WmsGetMap_LayerIndex_ReportsLayerNotDefined()
    {
        var response = await _fixture.Client.GetAsync($"{WmsPath}{GetMapQuery}{WebAppFixture.TestLayerId}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("LayerNotDefined");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetCapabilities_PublishedService_IdentifiesLayersServiceColonLayer()
    {
        var capabilities = await GetXmlAsync($"{WmtsPath}?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");

        var layerIdentifiers = capabilities.Descendants(WmtsNamespace + "Layer")
            .Elements(OwsNamespace + "Identifier")
            .Select(static identifier => identifier.Value)
            .ToArray();
        layerIdentifiers.Should().Contain(WebAppFixture.TestOgcLayerName);
        layerIdentifiers.Should().NotContain(WebAppFixture.TestLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetTile_ReadableLayerName_ReturnsPng()
    {
        var response = await _fixture.Client.GetAsync($"{WmtsPath}{GetTileQuery}{WebAppFixture.TestOgcLayerName}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetTile_LayerIndex_RejectsLayer()
    {
        var response = await _fixture.Client.GetAsync($"{WmtsPath}{GetTileQuery}{WebAppFixture.TestLayerId}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("InvalidParameterValue");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetCapabilities_ReadableLayerName_EscapesLayerInTileResourceUrl()
    {
        var capabilities = await GetXmlAsync($"{WmtsPath}?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        var layer = capabilities.Descendants(WmtsNamespace + "Layer")
            .Single(candidate => candidate.Element(OwsNamespace + "Identifier")?.Value == WebAppFixture.TestOgcLayerName);
        var template = layer.Elements(WmtsNamespace + "ResourceURL")
            .First(resource => resource.Attribute("resourceType")?.Value == "tile")
            .Attribute("template")!.Value;

        template.Should().Contain($"/{Uri.EscapeDataString(WebAppFixture.TestOgcLayerName)}/{{Style}}/");
        var response = await _fixture.Client.GetAsync(new Uri(SubstituteTileTemplate(template, layer)).PathAndQuery);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Metadata)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    [Endpoint("GET /wfs")]
    public async Task WfsGetCapabilities_PublishedService_NamesTypesServiceColonLayer()
    {
        var capabilities = await GetXmlAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");

        var typeNames = capabilities.Descendants(WfsNamespace + "FeatureType")
            .Elements(WfsNamespace + "Name")
            .Select(static name => name.Value)
            .ToArray();
        typeNames.Should().Contain(WebAppFixture.TestOgcLayerName);
        typeNames.Should().NotContain(name => name.Contains("pub-", StringComparison.Ordinal));
        capabilities.Root!.GetNamespaceOfPrefix(WebAppFixture.TestServiceId)
            .Should().Be(XNamespace.Get(WebAppFixture.TestWfsNamespaceUri));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task WfsGetFeature_ReadableTypeName_ReturnsReadableFeatureIds()
    {
        var response = await _fixture.Client.GetAsync($"{GetFeatureQuery}{WebAppFixture.TestOgcLayerName}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var feature = XDocument.Parse(body)
            .Descendants(XNamespace.Get(WebAppFixture.TestWfsNamespaceUri) + WebAppFixture.TestOgcLayerLocalName)
            .Should().ContainSingle().Subject;
        feature.Attribute(XNamespace.Get("http://www.opengis.net/gml/3.2") + "id")!.Value
            .Should().StartWith(WebAppFixture.TestWfsFeatureIdPrefix);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task WfsGetFeature_ReadableFeatureId_ReturnsThatFeature()
    {
        var featureId = $"{WebAppFixture.TestWfsFeatureIdPrefix}1";

        var response = await _fixture.Client.GetAsync(
            $"{GetFeatureQuery}{WebAppFixture.TestOgcLayerName}&RESOURCEID={featureId}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain($"gml:id=\"{featureId}\"");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Query)]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task WfsGetFeature_PublicationIdTypeName_ReportsUnknownType()
    {
        var response = await _fixture.Client.GetAsync($"{GetFeatureQuery}honua:pub-layer-0");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("InvalidParameterValue");
    }

    private static string SubstituteTileTemplate(string template, XElement layer)
    {
        var tileUrl = template.Replace("{Style}", "default", StringComparison.Ordinal)
            .Replace("{TileMatrixSet}", "WebMercatorQuad", StringComparison.Ordinal)
            .Replace("{TileMatrix}", "0", StringComparison.Ordinal)
            .Replace("{TileRow}", "0", StringComparison.Ordinal)
            .Replace("{TileCol}", "0", StringComparison.Ordinal);
        foreach (var dimension in layer.Elements(WmtsNamespace + "Dimension"))
        {
            var identifier = dimension.Element(OwsNamespace + "Identifier")!.Value;
            var defaultValue = dimension.Element(WmtsNamespace + "Default")!.Value;
            tileUrl = tileUrl.Replace($"{{{identifier}}}", Uri.EscapeDataString(defaultValue), StringComparison.Ordinal);
        }

        return tileUrl;
    }

    private async Task<XDocument> GetXmlAsync(string requestUri)
    {
        var response = await _fixture.Client.GetAsync(requestUri);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return XDocument.Parse(body);
    }
}
