// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportEndpointTests : MapServerEndpointTestBase
{
    [IntegrationTheory]
    [InlineData("size=0,64")]
    [InlineData("size=64,-1")]
    [InlineData("size=nope")]
    [InlineData("dpi=0")]
    [InlineData("transparent=nope")]
    [InlineData("format=nope")]
    [InlineData("bboxSR=nope")]
    [InlineData("imageSR=nope")]
    [InlineData("imageSR=999999")]
    [InlineData("backgroundColor=nope")]
    [InlineData("layerDefs=nope")]
    [InlineData("layerTimeOptions=nope")]
    [InlineData("dynamicLayers=nope")]
    [InlineData("layers=show:foo")]
    [InlineData("layers=show:1,")]
    [InlineData("layers=show:999999")]
    [InlineData("time=not-a-time")]
    [InlineData("layerDefs=0:NONEXISTENT_FIELD=1")]
    [InlineData("""dynamicLayers=[{"id":7,"source":{"type":"mapLayer","mapLayerId":0},"drawingInfo":{"renderer":{"type":"heatmap"}}}]""")]
    [InlineData("""dynamicLayers=[{"id":7,"source":{"type":"mapLayer","mapLayerId":0}}]&layers=show:999999""")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithInvalidImageParameters_UsesResponseFormatErrorStatus(string invalidParameter)
    {
        foreach (var responseFormat in new[] { "json", "pjson", "image" })
        {
            using var response = await Fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&{invalidParameter}&f={responseFormat}");

            var expectedStatus = responseFormat == "image" ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
            response.StatusCode.Should().Be(expectedStatus);
            response.Content.Headers.ContentType?.MediaType.Should().Contain("json");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithGifFormat_ReturnsBadRequest()
    {
        // Format=gif must be rejected cleanly (400), and the
        // capability advertisement above must not promise it.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&format=gif&f=image");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithEmptyShowSelection_RendersEveryLayer()
    {
        // Layers=show: was rejected with "layers parameter contains an empty
        // layer id." That is exactly what stock QGIS sends when its GeoServices REST Server
        // connection is pointed at a MapServer's "(All layers)" entry - captured from
        // QGIS 3.44.14's own arcgismapserver provider, which means "no restriction" by
        // it. The service's layers each render individually, and an empty layers= already
        // produced the full image, so the keyword-with-no-ids spelling now does too.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=256,256&format=png&transparent=true&f=image&layers=show:");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().HaveCountGreaterThan(100);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithEmptyHideSelection_IncludesLayersHiddenByDefault()
    {
        var provider = Fixture.GetService<TestMetadataV2GraphProvider>();
        var snapshot = Fixture.GetCurrentV2GraphSnapshot();
        var mapResourceIds = snapshot.Graph.Publications
            .Where(publication => publication.ServiceId == "svc-test-map")
            .Select(publication => publication.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        mapResourceIds.Should().NotBeEmpty();
        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            Resources = snapshot.Graph.Resources.Select(resource => mapResourceIds.Contains(resource.Metadata.Id)
                ? resource with
                {
                    Display = resource.Display is { } display
                        ? display with { DefaultVisibility = false }
                        : new MetadataV2ObjectDisplay { DefaultVisibility = false },
                }
                : resource).ToArray(),
        }, schema: Fixture.CurrentSchema);

        var path = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=256,256&format=png&transparent=true&f=image";
        using var defaultResponse = await Fixture.Client.GetAsync(path);
        using var hiddenNoneResponse = await Fixture.Client.GetAsync(path + "&layers=hide:");
        defaultResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        hiddenNoneResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var defaultImage = await defaultResponse.Content.ReadAsByteArrayAsync();
        var hiddenNoneImage = await hiddenNoneResponse.Content.ReadAsByteArrayAsync();
        hiddenNoneImage.Should().NotEqual(defaultImage,
            "hide: must render even layers whose default visibility is false");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithEmptyIdInsideLayerList_IsStillRejected()
    {
        // The normalisation above is deliberately narrow: only a wholly empty selection
        // list is treated as no filter. An empty id *between* real ids stays malformed,
        // so a client that drops an id mid-list still learns it rather than silently
        // receiving an image for the wrong layer set.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=256,256&format=png&f=image&layers=show:1,,2");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("empty layer id");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithJpgPngFormat_ReturnsPngImage()
    {
        // Format=jpgpng was rejected with "Output format 'jpgpng' is not
        // supported." That is the Image Encoding QGIS's GeoServices REST Server connection
        // defaults to, so a stock QGIS user adding a Honua MapServer saw an empty canvas
        // and "Error 400: Bad Request" while identify, legend and the service document
        // all worked - found by driving QGIS 3.44.14 against the certification fixture.
        //
        // ImageServerExportHandler.TryResolveOutputFormat already accepted jpgpng and
        // normalised it to PNG. The two services must not disagree about a format GSR
        // defines identically for both, so MapServer now does the same: PNG preserves
        // transparency and is the safe lossless choice for the combined token.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=256,256&format=jpgpng&transparent=true&f=image");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().HaveCountGreaterThan(100);
    }

    [IntegrationTheory]
    [InlineData("bbox=garbage")]
    [InlineData("bbox=-180,-90,180,90&size=wide")]
    [InlineData("bbox=-180,-90,180,90&bboxSR=bogus")]
    [InlineData("bbox=-180,-90,180,90&format=bogus")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithInvalidParameter_AsImage_ReturnsStandardEnvelopeWithHttp400(string parameters)
    {
        // An image client expects raster bytes and cannot interpret a 200 "success" carrying a
        // JSON error envelope, so f=image refuses with a real HTTP 400 and the same envelope f=json gives.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?{parameters}&f=image");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var content = await response.Content.ReadAsStringAsync();
        response.Content.Headers.ContentType?.MediaType.Should().Contain("json");
        using var document = JsonDocument.Parse(content);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(["code", "message", "details"], content);
        error.GetProperty("details").EnumerateArray().Select(detail => detail.GetString())
            .Should().Contain(detail => detail!.StartsWith("CorrelationId: ", StringComparison.Ordinal), content);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedBbox_AsJson_ReturnsErrorEnvelopeWithHttp200()
    {
        // f=json keeps the established GeoServices convention (HTTP 200 + error body); only the
        // binary image path escalates to a real 4xx. Every JSON-format caller parses the body.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=garbage&f=json");

        await response.AssertGeoServicesErrorAsync(400);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithValidBbox_AsImage_ReturnsImage()
    {
        // CERT-RNDR-01: a valid image export must still render real image bytes and must not be
        // over-rejected by the malformed-bbox guard.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=256,256&format=png&transparent=true&f=image");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().StartWith("image/");
        (await response.Content.ReadAsByteArrayAsync()).Should().HaveCountGreaterThan(100);
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithDesktopClientJsonEnvelope_MatchesCommaEnvelope(bool usePost)
    {
        // Regression, captured from a desktop GSR client: changing only bbox to CSV made
        // its blank-map HTTP400 become PNG200. Retain the native precision.
        const string bbox = """
            {"xmin":-122.42168401826947,"ymin":37.765347945206912,"xmax":-122.40797808219641,"ymax":37.786301369864447,"spatialReference":{"wkid":4326,"latestWkid":4326}}
            """;
        const string commaBbox = "-122.42168401826947,37.765347945206912,-122.40797808219641,37.786301369864447";
        var parameters = new Dictionary<string, string>
        {
            ["bbox"] = bbox,
            ["bboxSR"] = "4326",
            ["imageSR"] = "4326",
            ["size"] = "469,717",
            ["dpi"] = "144",
            ["transparent"] = "true",
            ["rotation"] = "0",
            ["f"] = "image",
            ["format"] = "png32"
        };
        var endpoint = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export";
        using var content = new FormUrlEncodedContent(parameters);
        using var response = usePost
            ? await Fixture.Client.PostAsync(endpoint, content)
            : await Fixture.Client.GetAsync(endpoint + "?" + await content.ReadAsStringAsync());

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var actual = await response.Content.ReadAsByteArrayAsync();
        using var bitmap = SkiaSharp.SKBitmap.Decode(actual);
        bitmap.Should().NotBeNull();
        bitmap.Width.Should().Be(469);
        bitmap.Height.Should().Be(717);

        parameters["bbox"] = commaBbox;
        using var controlContent = new FormUrlEncodedContent(parameters);
        using var control = await Fixture.Client.GetAsync(endpoint + "?" + await controlContent.ReadAsStringAsync());
        control.StatusCode.Should().Be(HttpStatusCode.OK);
        actual.Should().Equal(await control.Content.ReadAsByteArrayAsync());
    }

    [IntegrationTheory]
    [InlineData(false, "-180.00000000000003,-121.2,181.2,120")]
    [InlineData(true, "-180.00000000000003,-121.2,181.2,120")]
    [InlineData(false, "{\"xmin\":-180.00000000000003,\"ymin\":-121.2,\"xmax\":181.2,\"ymax\":120,\"spatialReference\":{\"wkid\":4326,\"latestWkid\":4326}}")]
    [InlineData(true, "{\"xmin\":-180.00000000000003,\"ymin\":-121.2,\"xmax\":181.2,\"ymax\":120,\"spatialReference\":{\"wkid\":4326,\"latestWkid\":4326}}")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithPaddedGeographicEnvelope_ReturnsRequestedImage(bool usePost, string bbox)
    {
        var endpoint = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["bbox"] = bbox,
            ["bboxSR"] = "4326",
            ["imageSR"] = "4326",
            ["size"] = "301,201",
            ["dpi"] = "12",
            ["format"] = "png32",
            ["f"] = "image"
        });
        using var response = usePost
            ? await Fixture.Client.PostAsync(endpoint, content)
            : await Fixture.Client.GetAsync(endpoint + "?" + await content.ReadAsStringAsync());

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SkiaSharp.SKBitmap.Decode(bytes);
        bitmap.Should().NotBeNull();
        bitmap.Width.Should().Be(301);
        bitmap.Height.Should().Be(201);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithoutSpatialReference_UsesAdvertisedWebMercator()
    {
        // The service resource advertises EPSG:3857. Omitting bboxSR and imageSR must
        // not fall back to the native EPSG:4326, which would reject these ordinates
        // or report them in degrees.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-13600000,4400000,-13500000,4500000&size=64,64&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);
        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
        export.Extent!.SpatialReference.Wkid.Should().Be(3857);
        export.Extent.Xmin.Should().BeApproximately(-13600000, 0.01);
        export.Extent.Ymin.Should().BeApproximately(4400000, 0.01);
        export.Extent.Xmax.Should().BeApproximately(-13500000, 0.01);
        export.Extent.Ymax.Should().BeApproximately(4500000, 0.01);
    }

    [IntegrationTheory]
    [InlineData("-1,-1,1,1&bboxSR=4326", 3857, 111319.4908)]
    [InlineData("-111319,-111319,111319,111319&imageSR=4326", 4326, 0.999996)]
    [InlineData("-1,-1,1,1&bboxSR=%7B%22wkid%22%3A4326%7D&imageSR=%7B%22wkid%22%3A4326%7D", 4326, 1.0)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_SpatialReferences_DefaultIndependently(
        string boundsAndReferences, int expectedWkid, double expectedXmax)
    {
        using var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox={boundsAndReferences}&size=64,64&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);
        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
        export.Extent!.SpatialReference.Wkid.Should().Be(expectedWkid);
        export.Extent.Xmax.Should().BeApproximately(expectedXmax, expectedWkid == 3857 ? 0.1 : 0.00001);
    }

    [IntegrationTheory]
    [InlineData("-13600000,4500000,-13500000,4400000", 3857)]
    [InlineData("10,50,20,40", 4326)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMaxFirstYBbox_RendersTheOrderedEnvelope(
        string bbox, int srid)
    {
        var parts = bbox.Split(',');
        var ys = new[] { parts[1], parts[3] }.Select(y => double.Parse(y, CultureInfo.InvariantCulture)).ToArray();
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox={bbox}&bboxSR={srid}&imageSR={srid}&size=64,64&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);
        export.Should().NotBeNull(content);
        export!.Extent.Should().NotBeNull(content);
        export.Extent!.Ymin.Should().BeApproximately(ys.Min(), 0.01);
        export.Extent.Ymax.Should().BeApproximately(ys.Max(), 0.01);
        export.Extent.Xmin.Should().BeLessThan(export.Extent.Xmax);
    }

    [IntegrationTheory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"xmin\":-123,\"ymin\":37,\"xmax\":-122}")]
    [InlineData("{\"xmin\":null,\"ymin\":37,\"xmax\":-122,\"ymax\":38}")]
    [InlineData("{\"xmin\":\"NaN\",\"ymin\":37,\"xmax\":-122,\"ymax\":38}")]
    [InlineData("{\"xmin\":-123,\"ymin\":37,\"xmax\":1e999,\"ymax\":38}")]
    [InlineData("{\"xmin\":-123,\"ymin\":38,\"xmax\":-122,\"ymax\":37}")]
    [InlineData("{\"xmin\":-123,\"ymin\":37,\"xmax\":-123,\"ymax\":38}")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithInvalidJsonEnvelope_RetainsValidation(string bbox)
    {
        var endpoint = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export";
        foreach (var usePost in new[] { false, true })
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["bbox"] = bbox,
                ["bboxSR"] = "4326",
                ["f"] = "image"
            });
            using var response = usePost
                ? await Fixture.Client.PostAsync(endpoint, content)
                : await Fixture.Client.GetAsync(endpoint + "?" + await content.ReadAsStringAsync());

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await response.AssertGeoServicesErrorAsync(400);
        }
    }

    [IntegrationTheory]
    [InlineData("default", "")]
    [InlineData("dynamic", "")]
    [InlineData("default", "jpg")]
    [InlineData("dynamic", "jpeg")]
    [InlineData("default", "png8")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithAllLayersHidden_ReturnsBlankImage(string layerMode, string format)
    {
        var formatOptions = format.Length == 0 ? string.Empty : $"&format={format}&transparent={format == "png8"}";
        var dynamicLayers = layerMode == "dynamic"
            ? $"&dynamicLayers={Uri.EscapeDataString(BuildSimpleRendererDynamicLayersJson(dynamicLayerId: 7))}"
            : string.Empty;
        using var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export" +
            "?bbox=-180,-90,180,90&size=64,48&f=image&layers=show:-1" + dynamicLayers + formatOptions);

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(content));
        using var bitmap = SkiaSharp.SKBitmap.Decode(content);
        bitmap.Should().NotBeNull();
        bitmap.Width.Should().Be(64);
        bitmap.Height.Should().Be(48);
        if (format is "jpg" or "jpeg")
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/jpeg");
            content.Should().StartWith(new byte[] { 0xff, 0xd8, 0xff });
            bitmap.GetPixel(0, 0).Should().Be(SkiaSharp.SKColors.White);
            return;
        }

        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        if (format == "png8")
        {
            content[25].Should().Be(3, "PNG8 uses indexed color in IHDR");
            bitmap.GetPixel(0, 0).Alpha.Should().Be(0);
            return;
        }

        bitmap.GetPixel(0, 0).Should().Be(SkiaSharp.SKColors.White);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_ReturnsImageJson()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Width.Should().Be(256);
        export.Height.Should().Be(256);
        export.Extent.Should().NotBeNull();
        export.Scale.Should().NotBeNull();
        Uri.TryCreate(export.Href, UriKind.Absolute, out var href).Should().BeTrue("Esri clients download href as given");
        href!.Scheme.Should().BeOneOf(Uri.UriSchemeHttp, Uri.UriSchemeHttps);
        using var image = await Fixture.Client.GetAsync(href);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        using var bitmap = SkiaSharp.SKBitmap.Decode(await image.Content.ReadAsByteArrayAsync());
        bitmap.Should().NotBeNull("the stored image must survive disposal of the render surface");
        bitmap!.Width.Should().Be(export.Width);
        bitmap.Height.Should().Be(export.Height);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithDatelineCrossingBbox_ReturnsImageJson()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=170,-10,-170,10&bboxSR=4326&imageSR=4326&size=256,256&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Scale.Should().NotBeNull();
        export.Scale.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithWideDatelineCrossingBbox_In3857_PreservesWrappedExtent()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=10,-10,-10,10&bboxSR=4326&imageSR=3857&size=256,256&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
        export!.Extent!.Xmin.Should().BeGreaterThan(export.Extent.Xmax);
        export.Scale.Should().NotBeNull();
        export.Scale.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithProjectedBbox_In3857_ReturnsImageJson()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-20037508.34,-20037508.34,20037508.34,20037508.34&bboxSR=3857&imageSR=3857&size=256,256&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
        export.Scale.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithGeographicAxisOrderBbox_In4326_ReturnsImageJson()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-90,-180,90,180&bboxSR=4326&imageSR=4326&size=256,256&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
        export.Extent!.Xmin.Should().BeApproximately(-180, 1e-6);
        export.Extent.Ymin.Should().BeApproximately(-90, 1e-6);
        export.Extent.Xmax.Should().BeApproximately(180, 1e-6);
        export.Extent.Ymax.Should().BeApproximately(90, 1e-6);
        export.Scale.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_Post_ReturnsImageJson()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("bbox", "-180,-90,180,90"),
            new KeyValuePair<string, string>("size", "256,256"),
            new KeyValuePair<string, string>("f", "json")
        ]);

        var response = await Fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Width.Should().Be(256);
        export.Height.Should().Be(256);
        export.Extent.Should().NotBeNull();
        export.Href.Should().NotBeNullOrWhiteSpace();
        export.Scale.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/estimateExportTilesSize")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/estimateExportTilesSize")]
    public async Task MapServer_EstimateExportTilesSize_ReturnsStorageBackedEstimate()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/estimateExportTilesSize?f=json&levels=0&exportExtent=-180,-85,180,85&maxTiles=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var estimate = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportTilesEstimateResponse);

        estimate.Should().NotBeNull();
        estimate!.TileCount.Should().Be(1);
        estimate.Size.Should().BeGreaterThan(0);
        estimate.EstimatedSizeBytes.Should().Be(estimate.Size);
        estimate.MinZoom.Should().Be(0);
        estimate.MaxZoom.Should().Be(0);
        estimate.TilePackage.Should().BeFalse();
        estimate.StorageFormat.Should().Be("zip");
        estimate.ContentType.Should().Be("application/zip");
        estimate.ExceededTransferLimit.Should().BeFalse();

        // POST form-encoded equivalent must produce the same estimate.
        using var postPayload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("levels", "0"),
            new KeyValuePair<string, string>("exportExtent", "-180,-85,180,85"),
            new KeyValuePair<string, string>("maxTiles", "1"),
        ]);
        var postResponse = await Fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/estimateExportTilesSize",
            postPayload);

        var postContent = await postResponse.Content.ReadAsStringAsync();
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK, postContent);
        var postEstimate = JsonSerializer.Deserialize(postContent, MapServerJsonContext.Default.ExportTilesEstimateResponse);
        postEstimate.Should().NotBeNull();
        postEstimate!.TileCount.Should().Be(1);
        postEstimate.Size.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/estimateExportTilesSize")]
    public async Task MapServer_EstimateExportTilesSize_WholeWorldHighZoom_DoesNotMaterializeFullGrid()
    {
        // A whole-world high-zoom estimate (~6.9e10 tiles at z18) must not build the full coordinate
        // grid before applying maxTiles: that allocates hundreds of GB -> OOM. The count must be
        // computed first and the build bounded by maxTiles, so this returns promptly with the true
        // count, ExceededTransferLimit=true, and no out-of-memory.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/estimateExportTilesSize?f=json&minZoom=0&maxZoom=18&exportExtent=-180,-85,180,85&maxTiles=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var estimate = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportTilesEstimateResponse);

        estimate.Should().NotBeNull();
        // The reported count is the true (very large) total, but the build was bounded to maxTiles.
        estimate!.TileCount.Should().BeGreaterThan(1_000_000_000L);
        estimate.ExceededTransferLimit.Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/exportTiles")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/exportTiles")]
    public async Task MapServer_ExportTiles_WritesZipArchiveToCloudStorage()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/exportTiles?f=json&levels=0&exportExtent=-180,-85,180,85&maxTiles=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportTilesResponse);

        export.Should().NotBeNull();
        export!.JobStatus.Should().Be("esriJobSucceeded");
        export.TileCount.Should().Be(1);
        export.TilePackage.Should().BeFalse();
        export.StorageFormat.Should().Be("zip");
        export.ContentType.Should().Be("application/zip");
        export.ArchiveFileId.Should().NotBeNullOrWhiteSpace();
        export.DownloadUrl.Should().NotBeNullOrWhiteSpace();
        export.Files.Should().ContainSingle();
        export.Results.Should().NotBeNull();
        export.Results!.OutServiceUrl.Should().NotBeNull();

        // POST form-encoded equivalent must also succeed and write an archive.
        using var postPayload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("levels", "0"),
            new KeyValuePair<string, string>("exportExtent", "-180,-85,180,85"),
            new KeyValuePair<string, string>("maxTiles", "1"),
        ]);
        var postResponse = await Fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/exportTiles",
            postPayload);
        var postContent = await postResponse.Content.ReadAsStringAsync();
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK, postContent);
        var postExport = JsonSerializer.Deserialize(postContent, MapServerJsonContext.Default.ExportTilesResponse);
        postExport.Should().NotBeNull();
        postExport!.JobStatus.Should().Be("esriJobSucceeded");
        postExport.TileCount.Should().Be(1);
        var storage = Fixture.GetService<ICloudFileStorage>();
        var postedArchive = await storage.DownloadBytesAsync(postExport.ArchiveFileId!);
        await storage.DeleteAsync(postExport.ArchiveFileId!);
        using (var archive = new ZipArchive(new MemoryStream(postedArchive!), ZipArchiveMode.Read))
        {
            // A PNG states its width and height as big-endian numbers at bytes 16 and 20.
            await using var postedTile = archive.GetEntry("0/0/0.png")!.Open();
            var header = new byte[24];
            await postedTile.ReadExactlyAsync(header);
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)).Should().Be(256);
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)).Should().Be(256);
        }

        var fileId = export.ArchiveFileId!;
        try
        {
            var bytes = await storage.DownloadBytesAsync(fileId);

            bytes.Should().NotBeNull();
            bytes!.Length.Should().BeGreaterThan(0);
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var tileEntry = archive.GetEntry("0/0/0.png");
            tileEntry.Should().NotBeNull();

            await using var tileStream = tileEntry!.Open();
            var pngHeader = new byte[8];
            var read = await tileStream.ReadAsync(pngHeader.AsMemory(0, pngHeader.Length));

            read.Should().Be(pngHeader.Length);
            pngHeader.Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        }
        finally
        {
            await storage.DeleteAsync(fileId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/exportTiles")]
    public async Task MapServer_ExportTiles_WithStorageFormatTpk_WritesExplodedTilePackage()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/exportTiles?f=json&levels=0&exportExtent=-180,-85,180,85&maxTiles=1&storageFormat=tpk");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportTilesResponse);

        export.Should().NotBeNull();
        export!.JobStatus.Should().Be("esriJobSucceeded");
        export.TilePackage.Should().BeTrue();
        export.StorageFormat.Should().Be("tpk");
        export.ArchiveFileId.Should().NotBeNullOrWhiteSpace();

        var fileId = export.ArchiveFileId!;
        var storage = Fixture.GetService<ICloudFileStorage>();
        try
        {
            var bytes = await storage.DownloadBytesAsync(fileId);
            bytes.Should().NotBeNull();
            using var archive = new ZipArchive(new MemoryStream(bytes!), ZipArchiveMode.Read);

            // GSR exploded-cache layout: conf.xml + _alllayers/Lzz/Rrrrrrrrr/Cccccccc.png
            archive.Entries.Should().Contain(entry => entry.FullName.EndsWith("/conf.xml", StringComparison.Ordinal));
            archive.Entries.Should().Contain(entry => entry.FullName.EndsWith("/conf.cdi", StringComparison.Ordinal));
            var tileEntry = archive.Entries.FirstOrDefault(entry =>
                entry.FullName.Contains("_alllayers/L00/", StringComparison.Ordinal) &&
                entry.FullName.EndsWith(".png", StringComparison.Ordinal));
            tileEntry.Should().NotBeNull();
            tileEntry!.FullName.Should().Contain("R00000000");
            tileEntry.FullName.Should().Contain("C00000000");
        }
        finally
        {
            await storage.DeleteAsync(fileId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/exportTiles")]
    public async Task MapServer_ExportTiles_WithCompactStorageFormat_ReturnsBadRequest()
    {
        // Compact Cache V2 / TPKX now negotiates the durable async path rather than the old
        // "unsupported" rejection: a single-level request is instead rejected by the TPKX
        // validation, which requires at least two zoom levels.
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/exportTiles?f=json&levels=0&exportExtent=-180,-85,180,85&maxTiles=1&storageFormat=tpkx");

        var content = await response.Content.ReadAsStringAsync();
        await response.AssertGeoServicesErrorAsync(400);
        content.ToLowerInvariant().Should().Contain("zoom levels");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/estimateExportTilesSize")]
    public async Task MapServer_EstimateExportTilesSize_WithTpk_ReportsTilePackage()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/estimateExportTilesSize?f=json&levels=0&exportExtent=-180,-85,180,85&maxTiles=1&storageFormat=tpk");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var estimate = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportTilesEstimateResponse);

        estimate.Should().NotBeNull();
        estimate!.TilePackage.Should().BeTrue();
        estimate.StorageFormat.Should().Be("tpk");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task MapServer_GenerateKml_ReturnsValidKml_ForPointLineAndPolygonLayers()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();

        var response = await Fixture.Client.GetAsync($"/rest/services/{serviceName}/MapServer/generateKml?f=kml");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.google-earth.kml+xml");

        var document = XDocument.Parse(content);
        XNamespace kml = "http://www.opengis.net/kml/2.2";

        document.Root.Should().NotBeNull();
        document.Descendants(kml + "Point").Should().NotBeEmpty();
        document.Descendants(kml + "LineString").Should().NotBeEmpty();
        document.Descendants(kml + "Polygon").Should().NotBeEmpty();
        document.Descendants(kml + "Placemark").Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task MapServer_GenerateKml_Post_ReturnsValidKml()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "kml"
        });
        var response = await Fixture.Client.PostAsync(
            $"/rest/services/{serviceName}/MapServer/generateKml",
            form);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.google-earth.kml+xml");

        var document = XDocument.Parse(content);
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        document.Descendants(kml + "Placemark").Select(placemark => placemark.Element(kml + "name")?.Value).Should().BeEquivalentTo(
            "KML Point Feature", "KML Line Feature", "KML Polygon Feature", "KML Projected Point Feature");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task MapServer_GenerateKml_WithKmzFormat_ReturnsCompressedArchive()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();

        var response = await Fixture.Client.GetAsync($"/rest/services/{serviceName}/MapServer/generateKml?f=kmz&layers=110");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.google-earth.kmz");
        bytes.Length.Should().BeGreaterThan(0);

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var kmlEntry = archive.GetEntry("doc.kml");
        kmlEntry.Should().NotBeNull();

        using var kmlStream = kmlEntry!.Open();
        using var reader = new StreamReader(kmlStream);
        var kmlContent = await reader.ReadToEndAsync();

        var document = XDocument.Parse(kmlContent);
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        document.Descendants(kml + "Point").Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task MapServer_GenerateKml_WithProjectedLayer_ReturnsWgs84Coordinates()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();

        var response = await Fixture.Client.GetAsync($"/rest/services/{serviceName}/MapServer/generateKml?f=kml&layers=113");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var document = XDocument.Parse(content);
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        var coordinateText = document.Descendants(kml + "coordinates").Single().Value.Trim();
        var ordinates = coordinateText.Split(',', StringSplitOptions.TrimEntries);

        ordinates.Should().HaveCountGreaterThanOrEqualTo(2);
        double.Parse(ordinates[0], CultureInfo.InvariantCulture).Should().BeApproximately(-157.80, 0.0001);
        double.Parse(ordinates[1], CultureInfo.InvariantCulture).Should().BeApproximately(21.30, 0.0001);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithTime_ReturnsImageJson()
    {
        var time = System.Uri.EscapeDataString("2023-01-01T00:00:00Z,2023-01-10T00:00:00Z");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&time={time}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedTime_DoesNotLeakInputOrParserDetails()
    {
        const string sentinel = "MAP_TIME_SENTINEL";
        var malformedTime = Uri.EscapeDataString($"not-a-time-{sentinel}");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&time={malformedTime}");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Invalid time parameter.");
        content.Should().NotContain(sentinel);
        content.Should().NotContain("BytePositionInLine");
        content.Should().NotContain("LineNumber");
        content.Should().NotContain("System.Text.Json");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithLayerTimeOptions_ReturnsImageJson()
    {
        var layerTimeOptions = System.Uri.EscapeDataString(
            "{\"0\":{\"useTime\":true,\"time\":\"2023-01-01T00:00:00Z,2023-01-10T00:00:00Z\"}}");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&layerTimeOptions={layerTimeOptions}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithDynamicLayers_ReturnsImageJson()
    {
        var dynamicLayers = System.Uri.EscapeDataString(
            "[{\"id\":0,\"source\":{\"type\":\"mapLayer\",\"mapLayerId\":0},\"definitionExpression\":\"category = 'test'\"}]");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&dynamicLayers={dynamicLayers}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithDynamicLayerSimpleRenderer_ReturnsImageJson()
    {
        var dynamicLayers = Uri.EscapeDataString(BuildSimpleRendererDynamicLayersJson(dynamicLayerId: 7));
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&dynamicLayers={dynamicLayers}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithUnsupportedDynamicLayerRenderer_ReturnsBadRequest()
    {
        var dynamicLayers = Uri.EscapeDataString(
            """[{"id":7,"source":{"type":"mapLayer","mapLayerId":0},"drawingInfo":{"renderer":{"type":"heatmap"}}}]""");

        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&f=json&dynamicLayers={dynamicLayers}");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("unsupported drawingInfo renderer");
        content.Should().NotContain("System.Text.Json");
        content.Should().NotContain("BytePositionInLine");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithGdbVersion_IgnoresParameter()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&gdbVersion=QA");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedLayerDefs_DoesNotLeakJsonParserDetails()
    {
        var malformedLayerDefs = Uri.EscapeDataString("{\"0\":");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&layerDefs={malformedLayerDefs}");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("layerDefs contains invalid JSON.");
        content.Should().NotContain("BytePositionInLine");
        content.Should().NotContain("LineNumber");
        content.Should().NotContain("System.Text.Json");
    }

    // Accept the GSR layerDefs array form [{"layerId":N,"where":...}].
    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithJsonArrayLayerDefs_ReturnsOk()
    {
        var layerDefs = Uri.EscapeDataString(
            $$"""[{"layerId":{{WebAppFixture.TestLayerId}},"where":"1=1"}]""");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&layerDefs={layerDefs}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedDynamicLayers_DoesNotLeakJsonParserDetails()
    {
        var malformedDynamicLayers = Uri.EscapeDataString("[{\"id\":");
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&f=json&dynamicLayers={malformedDynamicLayers}");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("dynamicLayers contains invalid JSON.");
        content.Should().NotContain("BytePositionInLine");
        content.Should().NotContain("LineNumber");
        content.Should().NotContain("System.Text.Json");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithUnsupportedImageSr_DoesNotLeakTransformDetails()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=999999&size=256,256&f=json");

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Invalid spatial reference.");
        content.Should().NotContain("999999");
        content.Should().NotContain("NotSupportedException");
        content.Should().NotContain("System.");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedSizePair_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,,256&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithSizeExceedingAdvertisedMaximum_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export" +
            "?bbox=-180,-90,180,90&size=4097,2000&f=image");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedBackgroundColor_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&backgroundColor=255,,0,0&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithMalformedLayersDelimiter_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&layers=show:{WebAppFixture.TestLayerId},&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithInvalidLayerIdentifier_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&layers=show:{WebAppFixture.TestLayerId},foo&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithInvalidRequestedLayer_ReturnsBadRequest()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&layers=show:{WebAppFixture.TestLayerId},999999&f=json");

        await response.AssertGeoServicesErrorAsync(400);
    }

    // MapServer/export must accept the GeoServices-standard layers visibility
    // prefixes (show:/hide:/include:/exclude:), not just a bare id list.
    [Theory]
    [InlineData("show")]
    [InlineData("hide")]
    [InlineData("include")]
    [InlineData("exclude")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithLayersVisibilityPrefix_ReturnsImageJson(string prefix)
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&layers={prefix}:{WebAppFixture.TestLayerId}&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Width.Should().Be(256);
        export.Height.Should().Be(256);
        export.Extent.Should().NotBeNull();
        export.Href.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_WithBareLayerIdList_ReturnsImageJson()
    {
        var response = await Fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox=-180,-90,180,90&size=256,256&layers={WebAppFixture.TestLayerId}&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var export = JsonSerializer.Deserialize(content, MapServerJsonContext.Default.ExportImageResponse);

        export.Should().NotBeNull();
        export!.Extent.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_Post_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var response = await PostTextPlainJsonAsync("/export");

        await response.AssertGeoServicesErrorAsync(415, 500);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task MapServer_GenerateKml_Post_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var response = await PostTextPlainJsonAsync("/generateKml");

        await response.AssertGeoServicesErrorAsync(415, 500);
    }
}
