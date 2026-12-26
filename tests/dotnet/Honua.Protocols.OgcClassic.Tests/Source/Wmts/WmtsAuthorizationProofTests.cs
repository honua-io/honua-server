// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Collection("Database")]
public sealed class WmtsAuthorizationProofTests : OgcClassicAuthorizationProofTestBase
{
    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_GetTile_WithoutReadRole_IsRefusedAndReturnsNoTileBytes()
    {
        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
            "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0";

        using var denied = await Outsider().GetAsync(url);
        await AssertRefusedWithoutPayloadAsync(denied, HttpStatusCode.Forbidden);

        using var allowed = await Viewer().GetAsync(url);
        await AssertImageAsync(allowed);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_RestfulGetTile_WithoutReadRole_IsRefusedAndReturnsNoTileBytes()
    {
        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/" +
            $"{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0.png";

        using var denied = await Outsider().GetAsync(url);
        await AssertRefusedWithoutPayloadAsync(denied, HttpStatusCode.Forbidden);

        using var allowed = await Viewer().GetAsync(url);
        await AssertImageAsync(allowed);
    }

    [IntegrationTheory]
    [InlineData("kvp-mapserver")]
    [InlineData("kvp-ogc-alias")]
    [InlineData("restful")]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task Wmts_GetCapabilities_WithoutReadRole_IsRefusedAndReturnsNoLayerMetadata(string routeVariant)
    {
        var url = routeVariant switch
        {
            "kvp-mapserver" =>
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0",
            "kvp-ogc-alias" =>
                $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0",
            "restful" =>
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/1.0.0/WMTSCapabilities.xml",
            _ => throw new ArgumentOutOfRangeException(nameof(routeVariant), routeVariant, null),
        };

        using var denied = await Outsider().GetAsync(url);
        var deniedBody = await AssertRefusedWithoutPayloadAsync(denied, HttpStatusCode.Forbidden);
        deniedBody.Should().NotContain(WebAppFixture.TestOgcLayerName);

        using var allowed = await Viewer().GetAsync(url);
        var allowedBody = await allowed.Content.ReadAsStringAsync();
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody);
        allowed.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        allowedBody.Should().Contain(WebAppFixture.TestOgcLayerName);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task Wmts_CatalogCapabilities_FiltersRestrictedLayersAndIsNotSharedCached()
    {
        using var denied = await Outsider().GetAsync("/ogc/wmts");
        var deniedBody = await denied.Content.ReadAsStringAsync();
        denied.StatusCode.Should().Be(HttpStatusCode.OK, deniedBody);
        denied.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        deniedBody.Should().NotContain(WebAppFixture.TestOgcLayerName);
        denied.Headers.CacheControl?.Private.Should().BeTrue("/ogc/wmts is caller-filtered and must not be shared-cached");
        denied.Headers.CacheControl?.NoStore.Should().BeTrue("/ogc/wmts is caller-filtered and must not be stored");

        using var allowed = await Viewer().GetAsync("/ogc/wmts");
        var allowedBody = await allowed.Content.ReadAsStringAsync();
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody);
        allowed.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        allowedBody.Should().Contain(WebAppFixture.TestOgcLayerName);
        allowed.Headers.CacheControl?.Private.Should().BeTrue("/ogc/wmts is caller-filtered and must not be shared-cached");
        allowed.Headers.CacheControl?.NoStore.Should().BeTrue("/ogc/wmts is caller-filtered and must not be stored");
    }

    [IntegrationTheory]
    [InlineData("kvp-text")]
    [InlineData("kvp-json")]
    [InlineData("restful-text")]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    public async Task Wmts_GetFeatureInfo_WithoutReadRole_IsRefusedAndDisclosesNoAttributes(string routeVariant)
    {
        var url = routeVariant switch
        {
            "kvp-text" =>
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
                $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
                "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=text/plain",
            "kvp-json" =>
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
                $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
                "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json",
            "restful-text" =>
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/" +
                $"{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0/128/128.txt",
            _ => throw new ArgumentOutOfRangeException(nameof(routeVariant), routeVariant, null),
        };

        using var denied = await Outsider().GetAsync(url);
        await AssertRefusedWithoutPayloadAsync(denied, HttpStatusCode.Forbidden);

        using var allowed = await Viewer().GetAsync(url);
        var allowedBody = await allowed.Content.ReadAsStringAsync();
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody);
        allowedBody.Should().NotBeNullOrWhiteSpace();
    }
}
