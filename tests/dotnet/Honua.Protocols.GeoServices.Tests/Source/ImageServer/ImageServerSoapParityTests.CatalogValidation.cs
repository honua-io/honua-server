// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public sealed partial class ImageServerSoapParityTests
{
    [IntegrationTheory]
    [InlineData("""<FilterGeometry xsi:type="tns:PolygonN"><RingArray><Ring><PointArray><Point><X>0</X><Y>0</Y></Point><Point><X>0.14</X></Point><Point><X>0.14</X><Y>0.15</Y></Point><Point><X>0</X><Y>0</Y></Point></PointArray></Ring></RingArray><SpatialReference><WKID>4326</WKID></SpatialReference></FilterGeometry>""")]
    [InlineData("""<FilterGeometry xsi:type="tns:PolygonN"><RingArray><Ring><PointArray><Point><X>0</X><Y>0</Y></Point><Point><X>0.14</X><Y>NaN</Y></Point><Point><X>0.14</X><Y>0.15</Y></Point><Point><X>0</X><Y>0</Y></Point></PointArray></Ring></RingArray><SpatialReference><WKID>4326</WKID></SpatialReference></FilterGeometry>""")]
    [InlineData("""<FilterGeometry xsi:type="tns:PolylineN"><PathArray><Path><PointArray><Point><X>0</X><Y>0</Y></Point><Point><X>Infinity</X><Y>0.15</Y></Point></PointArray></Path></PathArray><SpatialReference><WKID>4326</WKID></SpatialReference></FilterGeometry>""")]
    [InlineData("""<FilterGeometry xsi:type="tns:MultipointN"><PointArray><Point><X>0</X><Y>0</Y></Point><Point><X>0.14</X></Point></PointArray><SpatialReference><WKID>4326</WKID></SpatialReference></FilterGeometry>""")]
    [InlineData("""<FilterGeometry xsi:type="tns:MultipointN"><PointArray><Point><X>0</X><Y>0</Y></Point><Point><X>NaN</X><Y>0.15</Y></Point></PointArray><SpatialReference><WKID>4326</WKID></SpatialReference></FilterGeometry>""")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.ImageServer, "GetCatalogItemIDs")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task CatalogSpatialFilter_MalformedVertexInPointPartOrMultipoint_ReturnsBadRequest(string filterGeometry)
    {
        var response = await PostSoapAsync(
            SpatialCatalogRequest(
                "GetCatalogItemIDs",
                $"""
                {filterGeometry}
                <SpatialRel>esriSpatialRelIntersects</SpatialRel>
                """));

        response.Status.Should().Be(HttpStatusCode.BadRequest, response.Body);
        response.Body.Should().Contain("Fault");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.ImageServer, "GetServiceInfo")]
    [InterfaceOperation(TestProtocols.ImageServer, "GetCatalogItems")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task GetServiceInfoAndCatalogItems_LoweredMaxPageSize_AdvertisesLimitAndSurfacesTruncation()
    {
        var fixture = await CreateFixtureWithMaxPageSizeAsync(maxPageSize: 1);
        try
        {
            var info = await PostSoapAsync(fixture, $"""<GetServiceInfo xmlns="{GeoServicesNamespace}" />""");
            info.Status.Should().Be(HttpStatusCode.OK, info.Body);
            IntValue(info.Document, "MaxRecordCount").Should().Be(1);

            var truncated = await PostSoapAsync(fixture, CatalogRequest("GetCatalogItems", "1=1"));
            truncated.Status.Should().Be(HttpStatusCode.BadRequest, truncated.Body);
            truncated.Body.Should().Contain("maximum record count");

            var single = await PostSoapAsync(fixture, CatalogRequest("GetCatalogItems", NameFilter));
            single.Status.Should().Be(HttpStatusCode.OK, single.Body);
            single.Document.Descendants().Where(element => element.Name.LocalName == "Record").Should().HaveCount(1);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.ImageServer, "GetCatalogItemIDs")]
    [InterfaceOperation(TestProtocols.ImageServer, "ComputeHistograms")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task CatalogAndComputeHistograms_DecimalCommaCoordinates_ReturnBadRequest()
    {
        var catalogResponse = await PostSoapAsync(
            SpatialCatalogRequest(
                "GetCatalogItemIDs",
                """
                <FilterGeometry xsi:type="tns:EnvelopeN">
                  <XMin>12,5</XMin>
                  <YMin>1</YMin>
                  <XMax>20</XMax>
                  <YMax>2</YMax>
                  <SpatialReference><WKID>4326</WKID></SpatialReference>
                </FilterGeometry>
                <SpatialRel>esriSpatialRelIntersects</SpatialRel>
                """));
        catalogResponse.Status.Should().Be(HttpStatusCode.BadRequest, catalogResponse.Body);

        var histogramResponse = await PostSoapAsync(
            $"""
            <ComputeHistograms xmlns="{GeoServicesNamespace}" xmlns:xsi="{XsiNamespace}">
              <Geometry xsi:nil="true" />
              <MosaicRule xsi:nil="true" />
              <PixelSize xsi:type="tns:PointN"><X>12,5</X><Y>1</Y></PixelSize>
              <RenderingRule xsi:nil="true" />
            </ComputeHistograms>
            """);
        histogramResponse.Status.Should().Be(HttpStatusCode.BadRequest, histogramResponse.Body);
    }

    private static async Task<WebAppFixture> CreateFixtureWithMaxPageSizeAsync(int maxPageSize)
    {
        var rasterStore = CreateRasterStore();
        var coverageStore = CreateCoverageStore(registerCoverage: false);
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IRasterStore>();
            services.AddSingleton(rasterStore);
            services.RemoveAll<IMultidimensionalCoverageStore>();
            services.AddSingleton(coverageStore);
            services.PostConfigure<LimitsOptions>(options => options.MaxPageSize = maxPageSize);
        });
        await fixture.InitializeAsync();
        return fixture;
    }
}
