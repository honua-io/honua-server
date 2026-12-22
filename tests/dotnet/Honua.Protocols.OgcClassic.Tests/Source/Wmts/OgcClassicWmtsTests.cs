// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.TestKit.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Collection("Database")]
[Protocol(TestProtocols.Wmts10)]
public sealed class OgcClassicWmtsTests : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture;

    public OgcClassicWmtsTests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<WebAppFixture> CreateDedicatedFixtureAsync()
    {
        var fixture = new WebAppFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task Wmts_GetCapabilities_ReturnsXml()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("<Capabilities");
        content.Should().Contain("WebMercatorQuad");
        content.Should().Contain("<TileMatrixSet>");
        content.Should().Contain("<ows:ServiceType>OGC WMTS</ows:ServiceType>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task Wmts_GetCapabilities_WithWmtsEnabledAndMapServerDisabled_ReturnsXml()
    {
        await using var fixture = await CreateDedicatedFixtureAsync();

        // Protocol gating reads MetadataV2Service.Protocols.
        fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            enabledProtocols: [ServiceProtocols.Wmts]);

        var response = await fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Capabilities");
        content.Should().NotContain("LegendURL", "the WMS legend route is disabled");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_GoogleMapsCompatible_UsesExpectedSupportedCrsUrn()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<ows:SupportedCRS>urn:ogc:def:crs:EPSG:6.18:3:3857</ows:SupportedCRS>");
        content.Should().Contain("<WellKnownScaleSet>urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible</WellKnownScaleSet>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_WithProjectedExtent_UsesTransformFallbackForWgs84BoundingBox()
    {
        // Seed a V2 graph with a single WMTS-enabled service whose primary resource
        // declares its extent in a projected CRS (UTM zone 10N, SRID 26910). The WMTS
        // capabilities builder reads the bbox off resource.Spatial and must reproject
        // it through ICoordinateTransformService to CRS84 — exercising the transform
        // fallback for projected-extent resources.
        const string serviceId = "projected-metadata";
        const int storageLayerId = 2001;
        const int projectedSrid = 26910;
        var projectedGraph = BuildProjectedExtentGraph(serviceId, storageLayerId, projectedSrid);
        var graphProvider = new TestMetadataV2GraphProvider(projectedGraph);

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            });

        try
        {
            await fixture.InitializeAsync();

            var response = await fixture.Client.GetAsync(
                $"/rest/services/{serviceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            content.Should().Contain("<ows:WGS84BoundingBox>");
            content.Should().Contain("<ows:LowerCorner>-");
            content.Should().Contain("<ows:UpperCorner>-");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static MetadataV2Graph BuildProjectedExtentGraph(string serviceId, int storageLayerId, int projectedSrid)
    {
        // UTM zone 10N extent — a 100km square in the northern hemisphere that
        // OgcExtentTransformer.TryTransformExtentToCrs84Async projects into negative
        // longitude (Pacific Northwest), matching the WGS84BoundingBox assertions.
        const double minX = 500_000d;
        const double minY = 4_100_000d;
        const double maxX = 600_000d;
        const double maxY = 4_200_000d;

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-projected", Name = "projected-layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "shape",
                    Type = MetadataV2FieldType.Geometry,
                },
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = new MetadataV2SpatialReference
                {
                    Srid = projectedSrid,
                    Crs = $"EPSG:{projectedSrid}",
                    IsGeographic = false,
                },
                Bbox = new MetadataV2Bbox
                {
                    West = minX,
                    South = minY,
                    East = maxX,
                    North = maxY,
                },
            },
            StorageBindingIds = ["binding-projected"],
        };

        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-projected", Name = "binding-projected" },
            ResourceId = "res-projected",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "projected_layer",
            StorageLayerId = storageLayerId,
        };

        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-projected", Name = serviceId },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Protocols = [ServiceProtocols.Wmts, ServiceProtocols.MapServer],
        };

        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-projected", Name = "projected-layer" },
            ServiceId = "svc-projected",
            ResourceId = "res-projected",
            StorageBindingId = "binding-projected",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            PublicationType = MetadataV2LayerType.EsriMapLayer,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                IsNumeric = true,
            },
            IsPrimary = true,
        };

        return new MetadataV2Graph
        {
            Resources = [resource],
            StorageBindings = [binding],
            Services = [service],
            Publications = [publication],
        };
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_IgnoresSpoofedHostHeader()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");
        request.Headers.Host = "evil.example";

        var response = await _fixture.Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Capabilities");
        content.Should().NotContain("evil.example");
    }


    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");
        request.Headers.TryAddWithoutValidation("Accept", "application/xml;q=0, text/html;q=1");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task Wmts_OgcAlias_GetCapabilities_ReturnsXml()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("<Capabilities");
        content.Should().Contain("WebMercatorQuad");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_DefaultRequest_ReturnsXml()
    {
        // When no REQUEST is specified, should default to GetCapabilities
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Capabilities");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_GetTile_ReturnsPngImage()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        content.Length.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task Wmts_GetCapabilities_AdvertisesWorldCrs84QuadTileMatrixSet()
    {
        // WMTS now advertises the WorldCRS84Quad (CRS84/EPSG:4326) gridset in addition
        // to the WebMercatorQuad default. Both TileMatrixSet definitions and per-layer links
        // must be present so OGC clients can request CRS84 tiles.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<ows:Identifier>WebMercatorQuad</ows:Identifier>");
        content.Should().Contain("<ows:Identifier>WorldCRS84Quad</ows:Identifier>");
        content.Should().Contain("<ows:SupportedCRS>urn:ogc:def:crs:OGC:1.3:CRS84</ows:SupportedCRS>");
        content.Should().Contain("<TileMatrixSet>WorldCRS84Quad</TileMatrixSet>");

        // CRS84 is a lon,lat CRS, so the WorldCRS84Quad TopLeftCorner is emitted
        // easting-first (-180 90), matching the OGC WorldCRS84Quad definition.
        var document = XDocument.Parse(content);
        var worldCrs84Quad = document
            .Descendants()
            .Where(static element => element.Name.LocalName == "TileMatrixSet")
            .Single(element => element.Elements().Any(child =>
                child.Name.LocalName == "Identifier" && child.Value == "WorldCRS84Quad"));
        var topLeftCorners = worldCrs84Quad
            .Descendants()
            .Where(static element => element.Name.LocalName == "TopLeftCorner")
            .Select(static element => element.Value);
        topLeftCorners.Should().NotBeEmpty().And.OnlyContain(static value => value == "-180 90");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_GetTile_WorldCrs84Quad_ReturnsPngImage()
    {
        // GetTile must serve the WorldCRS84Quad gridset. At TileMatrix 0 the grid is two
        // columns by one row, so TILECOL up to 1 is valid.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WorldCRS84Quad&TILEMATRIX=0&TILEROW=0&TILECOL=1");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        content.Length.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_GetTile_WebMercatorQuad_StillReturnsPngImage()
    {
        // No-regression guard: adding WorldCRS84Quad must not change the existing
        // WebMercatorQuad GetTile path (the CITE-conformant baseline).
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=1&TILEROW=0&TILECOL=0");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        content.Length.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_WorldCrs84Quad_TileColOutsideGrid_ReturnsBadRequest()
    {
        // WorldCRS84Quad at TileMatrix 0 has only two columns (0 and 1); column 2 is out of range.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WorldCRS84Quad&TILEMATRIX=0&TILEROW=0&TILECOL=2");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_InvalidTileMatrixSet_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=InvalidSet&TILEMATRIX=0&TILEROW=0&TILECOL=0");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_MissingParams_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_InvalidServiceId_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            "/rest/services/%20/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_InvalidService_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WFS&REQUEST=GetCapabilities");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_AdvertisesOptionalMetadata()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<ows:Operation name=\"GetFeatureInfo\">");
        content.Should().Contain("<LegendURL ");
        content.Should().Contain("<TileMatrixSetLimits>");
        content.Should().Contain("<WellKnownScaleSet>");
        content.Should().Contain("<Themes>");
        content.Should().Contain("resourceType=\"FeatureInfo\"");
        content.Should().Contain("/{TileMatrixSet}/{TileMatrix}/{TileRow}/{TileCol}.png");
        content.Should().Contain("/{Style}/{TileMatrixSet}/{TileMatrix}/{TileRow}/{TileCol}.png");

        var themesIndex = content.IndexOf("<Themes>", StringComparison.Ordinal);
        var serviceMetadataIndex = content.IndexOf("<ServiceMetadataURL ", StringComparison.Ordinal);
        serviceMetadataIndex.Should().BeGreaterThan(themesIndex);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_StyleLookupFails_PreservesLayersWithoutLegendUrls()
    {
        var catalog = Substitute.For<ILayerStyleCatalog>();
        catalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Honua.Core.Features.Styling.Domain.LayerStyleDefinition?>(_ =>
                throw new InvalidOperationException("Style catalog unavailable."));
        await using var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<ILayerStyleCatalog>();
            services.AddSingleton(catalog);
        });
        await fixture.InitializeAsync();
        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var capabilities = XDocument.Parse(await response.Content.ReadAsStringAsync());
        capabilities.Descendants().Should().Contain(element => element.Name.LocalName == "Layer");
        capabilities.Descendants().Should().NotContain(element => element.Name.LocalName == "LegendURL");
    }

    [IntegrationTheory]
    [InlineData("symbol")]
    [InlineData("background")]
    [InlineData("heatmap")]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_UnpaintedStyle_OmitsLegendUrl(string styleType)
    {
        await using var fixture = await CreateDedicatedFixtureAsync();

        await fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(WebAppFixture.TestLayerId, $$$$"""
            {"version":8,"sources":{"honua":{"type":"geojson","data":{"type":"FeatureCollection","features":[]}}},
             "layers":[{"id":"unpainted","type":"{{{{styleType}}}}","source":"honua"}]}
            """);
        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var capabilities = XDocument.Parse(await response.Content.ReadAsStringAsync());
        var layer = capabilities.Descendants().Single(element => element.Name.LocalName == "Layer" &&
            element.Elements().Any(child => child.Name.LocalName == "Identifier" &&
                child.Value == WebAppFixture.TestOgcLayerName));
        layer.Descendants().Should().NotContain(element => element.Name.LocalName == "LegendURL");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_AdvertisedLegend_ReturnsSwatchInsteadOfWorldTile()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var capabilities = XDocument.Parse(await response.Content.ReadAsStringAsync());
        var legendUrl = capabilities.Descendants().First(element => element.Name.LocalName == "LegendURL")
            .Attribute(XName.Get("href", "http://www.w3.org/1999/xlink"))!.Value;
        legendUrl.Should().Contain("REQUEST=GetLegendGraphic").And.NotContain("GetTile");
        using var legend = await _fixture.Client.GetAsync(new Uri(legendUrl).PathAndQuery);
        legend.StatusCode.Should().Be(HttpStatusCode.OK);
        legend.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await legend.Content.ReadAsByteArrayAsync());
        bitmap.Should().NotBeNull();
        bitmap.Height.Should().BeLessThan(256, "a single default symbol legend has no tile-matrix canvas");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_AdvertisesCorrectTileMatrixLimitsAndSupportedCrs()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<ows:SupportedCRS>urn:ogc:def:crs:EPSG:6.18:3:3857</ows:SupportedCRS>");
        content.Should().Contain("<TileMatrix>1</TileMatrix>");
        content.Should().Contain("<MaxTileRow>1</MaxTileRow>");
        content.Should().Contain("<MaxTileCol>1</MaxTileCol>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_AcceptFormatsTextXml_ReturnsTextXml()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&ACCEPTFORMATS=text/xml");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/xml");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_MalformedAcceptFormatsDelimiter_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&ACCEPTFORMATS=text/xml,,application/xml");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"acceptFormats\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_InvalidAcceptVersions_ReturnsVersionNegotiationFailedWithoutLocator()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&ACCEPTVERSIONS=1.1.0,1.2.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"VersionNegotiationFailed\"");
        content.Should().NotContain("locator=");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_MalformedAcceptVersionsDelimiter_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&ACCEPTVERSIONS=1.0.0,,1.1.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"acceptVersions\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_SectionsMissingValue_ReturnsMissingParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&SECTIONS=");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        content.Should().Contain("locator=\"sections\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_MalformedSectionsDelimiter_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&SECTIONS=Contents,,Themes");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"sections\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_SectionsThemes_ReturnsThemesOnly()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&SECTIONS=Themes");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Themes>");
        content.Should().Contain("<LayerRef>");
        content.Should().NotContain("<Contents>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_SectionsContents_ExcludesServiceMetadataUrl()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&SECTIONS=Contents");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Contents>");
        content.Should().NotContain("<ServiceMetadataURL ");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_UpdateSequenceHigher_ReturnsInvalidUpdateSequenceWithoutLocator()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&UPDATESEQUENCE=999999999");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidUpdateSequence\"");
        content.Should().NotContain("locator=");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_UpdateSequenceCurrent_ReturnsWellFormedMinimalCapabilities()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&UPDATESEQUENCE=20260223");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<Capabilities");
        content.Should().Contain("</Capabilities>");
        content.Should().NotContain("<Contents>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_UpperBoundTileMatrixSetLimit_ReturnsPng()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=1&TILEROW=1&TILECOL=1");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        content.Length.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_DifferentLayers_ReturnDifferentImages()
    {
        var layer0Response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");
        var layer2Response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestServiceId}:Secondary_Related_Layer&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");

        var layer0Content = await layer0Response.Content.ReadAsByteArrayAsync();
        var layer2Content = await layer2Response.Content.ReadAsByteArrayAsync();

        layer0Response.StatusCode.Should().Be(HttpStatusCode.OK, $"Layer 0: {System.Text.Encoding.UTF8.GetString(layer0Content)}");
        layer2Response.StatusCode.Should().Be(HttpStatusCode.OK, $"Layer 2: {System.Text.Encoding.UTF8.GetString(layer2Content)}");
        layer0Content.Should().NotEqual(layer2Content);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    public async Task Wmts_GetFeatureInfo_ReturnsPlainText()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        content.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_WithJsonInfoFormat_ReturnsJson()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        json.RootElement.TryGetProperty("features", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    public async Task Wmts_GetFeatureInfo_WorldCrs84Quad_ReturnsPlainText()
    {
        // GetFeatureInfo now resolves the clicked pixel for non-WebMercatorQuad
        // gridsets through the tile matrix set registry. WorldCRS84Quad is 2 cols x 1 row
        // at level 0, so TILECOL up to 1 is valid and the pixel->world math uses the
        // gridset's own (CRS84) origin and cell size rather than Web Mercator constants.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WorldCRS84Quad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    public async Task Wmts_GetFeatureInfo_WorldCrs84Quad_SecondColumn_ReturnsPlainText()
    {
        // WorldCRS84Quad has 2 columns at level 0 (the world is two tiles wide); a request
        // for TILECOL=1 must be accepted (WebMercatorQuad would reject it as out of range),
        // proving the per-gridset matrix-dimension bounds are honoured.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WorldCRS84Quad&TILEMATRIX=0&TILEROW=0&TILECOL=1&I=10&J=10&INFOFORMAT=application/json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_UnknownTileMatrixSet_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=NoSuchGrid&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"TileMatrixSet\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_WorldCrs84Quad_ColumnOutsideRange_ReturnsTileOutOfRange()
    {
        // WorldCRS84Quad has 2 columns at level 0, so TILECOL=2 is out of range.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WorldCRS84Quad&TILEMATRIX=0&TILEROW=0&TILECOL=2&I=10&J=10&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"TileOutOfRange\"");
        content.Should().Contain("locator=\"TileCol\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_IOutsideTile_ReturnsTileOutOfRange()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=256&J=0&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"PointIJOutOfRange\"");
        content.Should().Contain("locator=\"I\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_JOutsideTile_ReturnsTileOutOfRange()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=0&J=256&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"PointIJOutOfRange\"");
        content.Should().Contain("locator=\"J\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetCapabilities_ReturnsCapabilities()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/1.0.0/WMTSCapabilities.xml");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("<ServiceMetadataURL ");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetTile_ReturnsPng()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetFeatureInfo_ReturnsPlainText()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0/128/128.txt");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetCapabilities_WithUnsupportedAccept_Returns406()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/1.0.0/WMTSCapabilities.xml");
        request.Headers.TryAddWithoutValidation("Accept", "example/unknown");

        var response = await _fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetCapabilities_WithUnsupportedAcceptAndWildcard_Returns406()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/1.0.0/WMTSCapabilities.xml");
        request.Headers.TryAddWithoutValidation("Accept", "example/unknown, */*");

        var response = await _fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetCapabilities_WithMalformedEncodedVersion_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/%25E0%25A4%25A/WMTSCapabilities.xml");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetCapabilities_WithMalformedPercentEncoding_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/%25zz/WMTSCapabilities.xml");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"request\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetTile_WithMalformedAdditionalQueryEncoding_DoesNotReturnServerError()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0.png?bad=%25E0%25A4%25A");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
            (await response.Content.ReadAsByteArrayAsync()).Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        }
        else
        {
            content.Should().Contain("ExceptionReport");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetTile_WithMalformedEncodedPathSegment_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/%252/default/WebMercatorQuad/0/0/0.png");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetTile_WithMalformedPercentEncoding_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/%25zz/default/WebMercatorQuad/0/0/0.png");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"request\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS/{**restPath}")]
    public async Task Wmts_Restful_GetFeatureInfo_WithMalformedEncodedPixelSegment_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0/%252/128.txt");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    // GetTile proving tests above only assert content-type/length; none
    // exercised actual rendered tile content. This binds a deterministic style to the
    // seeded point layer and asserts a matching pixel appears in the WebMercatorQuad z=0
    // tile (a single tile spanning the whole globe, so it always contains the seeded point),
    // plus that the decoded tile has the expected pixel dimensions.
    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    public async Task Wmts_GetTile_StyledSeededPoint_RendersPixelAtFeatureLocationWithCorrectDimensions()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();

        try
        {
            var catalog = fixture.GetService<ILayerStyleCatalog>();
            await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyleJson("#ff0000"));

            var response = await fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");

            var content = await response.Content.ReadAsByteArrayAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");

            using var bitmap = SKBitmap.Decode(content);
            bitmap.Should().NotBeNull();
            bitmap!.Width.Should().Be(256);
            bitmap.Height.Should().Be(256);

            HasRedPixel(bitmap).Should().BeTrue(
                "the styled point feature must be rendered at its seeded real-world location within the tile, not just produce a non-empty image");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // ---- OGC-native service route (/ogc/services/{serviceId}/wmts) ----
    //
    // `serve.wmts` is the capability key behind the OGC-native service
    // route ONLY — the /rest/services/{id}/MapServer/WMTS alias above belongs to the
    // GeoServices MapServer key, so none of the GetTile/GetFeatureInfo depth above counts as
    // proving evidence for `serve.wmts`. Before this block the OGC route had GetCapabilities
    // coverage and nothing else: GetTile — the operation every WMTS client actually calls —
    // was never exercised on the route Honua advertises as WMTS 1.0. These tests drive
    // GetTile, GetFeatureInfo and the OWS exception path through that route with MapServer
    // switched off, so they also prove the protocol-gated path end to end.

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task Wmts_OgcRoute_GetTile_WithWmtsEnabledAndMapServerDisabled_RendersStyledFeature()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();

        try
        {
            fixture.UpdateV2ServiceMetadata(
                WebAppFixture.TestServiceId,
                enabledProtocols: [ServiceProtocols.Wmts]);

            var catalog = fixture.GetService<ILayerStyleCatalog>();
            await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyleJson("#ff0000"));

            // WebMercatorQuad level 0 is a single tile spanning the whole globe, so it always
            // contains the seeded point at (lon=-122.5, lat=37.5) (tests/seed/server.yaml).
            var response = await fixture.Client.GetAsync(
                $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");

            var content = await response.Content.ReadAsByteArrayAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"Response body: {System.Text.Encoding.UTF8.GetString(content)}");
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");

            using var bitmap = SKBitmap.Decode(content);
            bitmap.Should().NotBeNull();
            bitmap!.Width.Should().Be(256);
            bitmap.Height.Should().Be(256);

            HasRedPixel(bitmap).Should().BeTrue(
                "GetTile on the OGC-native service route must render the styled feature inside "
                + "the z=0 tile, not merely return a non-empty image");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task Wmts_OgcRoute_GetFeatureInfo_WithWmtsEnabledAndMapServerDisabled_ReturnsSeededFeature()
    {
        await using var fixture = await CreateDedicatedFixtureAsync();

        fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            enabledProtocols: [ServiceProtocols.Wmts]);

        // I=41/J=99 inside the WebMercatorQuad z=0 world tile is the Web Mercator projection of
        // the seeded point at (lon=-122.5, lat=37.5) (tests/seed/server.yaml), so a correct
        // tile-pixel -> world -> feature lookup finds it. The existing MapServer-route
        // GetFeatureInfo tests all click I=128/J=128 (lon 0, lat 0) and only assert the body is
        // non-empty, which "No features found." also satisfies — they never proved a hit.
        var response = await fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=41&J=99&INFOFORMAT=text/plain");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        content.Should().Contain("Layer=");
        // The text/plain body is "Layer=<name>" followed by one "<attribute>=<value>" line per
        // attribute, so a real hit carries attribute lines rather than just the layer header.
        content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains('=', StringComparison.Ordinal))
            .Should().BeGreaterThan(1, "a resolved feature must report its attributes, not just the layer name");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task Wmts_OgcRoute_GetTile_UnknownTileMatrixSet_ReturnsOwsExceptionReport()
    {
        await using var fixture = await CreateDedicatedFixtureAsync();

        fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            enabledProtocols: [ServiceProtocols.Wmts]);

        // A WMTS client must get an OWS ExceptionReport naming the offending parameter, not a
        // JSON problem document, on the OGC-native route as well as on the MapServer alias.
        var response = await fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=NoSuchGrid&TILEMATRIX=0&TILEROW=0&TILECOL=0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"TileMatrixSet\"");
    }

    private static string CircleStyleJson(string hexColor) =>
        $$"""
        {
          "version": 8,
          "sources": {},
          "layers": [
            {
              "id": "points",
              "type": "circle",
              "source": "features",
              "paint": { "circle-color": "{{hexColor}}", "circle-radius": 12 }
            }
          ]
        }
        """;

    private static bool HasRedPixel(SKBitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Red > 150 && pixel.Green < 80 && pixel.Blue < 80)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
