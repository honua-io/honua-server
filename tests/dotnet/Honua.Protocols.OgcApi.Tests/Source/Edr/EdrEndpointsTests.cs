// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Edr;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class EdrEndpointsTests : IAsyncLifetime
{
    private const long TestRasterId = 521;
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly WebAppFixture _fixture;

    public EdrEndpointsTests()
    {
        ConfigureRasterStore(_rasterStore);
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder => builder.UseSetting(
                "Capabilities:Experimental:serve.ogc-api-edr:Enabled", "true"))
            .ReplaceService(_rasterStore);
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /edr")]
    [Endpoint("GET /edr/conformance")]
    [Endpoint("GET /edr/collections")]
    [Endpoint("GET /edr/collections/{collectionId}")]
    public async Task Edr_MetadataEndpoints_ExposeCollectionsWithPositionAndCubeQueries()
    {
        var landing = await _fixture.Client.GetAsync("/edr");
        landing.StatusCode.Should().Be(HttpStatusCode.OK);

        var conformance = await _fixture.Client.GetAsync("/edr/conformance");
        var conformanceContent = await conformance.Content.ReadAsStringAsync();
        conformance.StatusCode.Should().Be(HttpStatusCode.OK);
        conformanceContent.Should().Contain("ogcapi-edr");

        using var collectionsDoc = await GetJsonAsync("/edr/collections");
        var collections = collectionsDoc.RootElement.GetProperty("collections").EnumerateArray().ToArray();
        collections.Should().ContainSingle();
        var collectionId = collections[0].GetProperty("id").GetString();
        collectionId.Should().Be(WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture));

        using var collectionDoc = await GetJsonAsync($"/edr/collections/{WebAppFixture.TestLayerId}");
        var dataQueries = collectionDoc.RootElement.GetProperty("data_queries");
        dataQueries.TryGetProperty("position", out _).Should().BeTrue();
        dataQueries.TryGetProperty("cube", out _).Should().BeTrue();
        collectionDoc.RootElement.GetProperty("parameter_names").TryGetProperty("band_1", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /edr")]
    [Endpoint("GET /edr/openapi.json")]
    public async Task Edr_LandingPage_LinksToApiDefinitionDescribingEveryEdrPath()
    {
        const string openApiMediaType = "application/vnd.oai.openapi+json;version=3.0";
        using var landing = await GetJsonAsync("/edr");
        var serviceDescription = landing.RootElement.GetProperty("links").EnumerateArray()
            .Should().ContainSingle(link => link.GetProperty("rel").GetString() == "service-desc").Subject;
        serviceDescription.GetProperty("type").GetString().Should().Be(openApiMediaType);

        var definition = await _fixture.Client.GetAsync(serviceDescription.GetProperty("href").GetString());
        var content = await definition.Content.ReadAsStringAsync();
        definition.StatusCode.Should().Be(HttpStatusCode.OK, content);
        definition.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.oai.openapi+json");

        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("servers")[0].GetProperty("url").GetString().Should().Be("/edr");
        document.RootElement.GetProperty("paths").EnumerateObject().Select(path => path.Name).Should().BeEquivalentTo(
            "/",
            "/conformance",
            "/openapi.json",
            "/collections",
            "/collections/{collectionId}",
            "/collections/{collectionId}/position",
            "/collections/{collectionId}/cube");

        (await _fixture.Client.GetAsync("/edr/openapi.json?unknown=1")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_ReturnsCoverageJsonPointSeries()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&datetime=2026-06-20T00:00:00.4Z");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/prs.coverage+json");

        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("type").GetString().Should().Be("Coverage");
        doc.RootElement.GetProperty("domain").GetProperty("domainType").GetString().Should().Be("PointSeries");
        doc.RootElement.GetProperty("domain").GetProperty("axes").GetProperty("t").GetProperty("values")
            .EnumerateArray().Select(value => value.GetString())
            .Should().Equal("2026-06-20T00:00:00.4Z");

        var range = doc.RootElement.GetProperty("ranges").GetProperty("band_1");
        range.GetProperty("values").EnumerateArray().First().GetDouble()
            .Should().BeApproximately(ExpectedBandValue(1, -122.4, 37.8), 1e-6);

        // Sub-second precision decides intersection: the whole second and an interval
        // ending 300 ms before the acquisition instant both select no data.
        foreach (var disjoint in new[] { "2026-06-20T00:00:00Z", "../2026-06-20T00:00:00.100Z" })
        {
            var disjointResponse = await _fixture.Client.GetAsync(
                $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&datetime={Uri.EscapeDataString(disjoint)}");
            disjointResponse.StatusCode.Should().Be(HttpStatusCode.NoContent, disjoint);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_Cube_ReturnsCoverageJsonGridSubset()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-122.5,37.7,-122.3,37.9&resolution-x=2");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("domain").GetProperty("domainType").GetString().Should().Be("Grid");
        var range = doc.RootElement.GetProperty("ranges").GetProperty("band_1");
        // 2x2 sampling grid.
        range.GetProperty("shape").EnumerateArray().Select(v => v.GetInt32()).Should().Equal(2, 2);
        range.GetProperty("values").GetArrayLength().Should().Be(4);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_InvalidCoords_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=notapoint");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_Cube_MissingBbox_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_ValidParameterNameSubset_ReturnsOnlyRequestedParameter()
    {
        using var doc = await GetJsonAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&parameter-name=band_2");

        doc.RootElement.GetProperty("parameters").EnumerateObject().Select(p => p.Name).Should().Equal("band_2");
        var ranges = doc.RootElement.GetProperty("ranges");
        ranges.EnumerateObject().Select(p => p.Name).Should().Equal("band_2");
        ranges.GetProperty("band_2").GetProperty("values").EnumerateArray().First().GetDouble()
            .Should().BeApproximately(ExpectedBandValue(2, -122.4, 37.8), 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_Cube_ValidParameterNameSubset_ReturnsOnlyRequestedParameters()
    {
        using var doc = await GetJsonAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-122.5,37.7,-122.3,37.9&resolution-x=2&parameter-name=band_1,band_3");

        var ranges = doc.RootElement.GetProperty("ranges");
        ranges.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("band_1", "band_3");
        AssertCubeValuesDerivedFromDomain(doc.RootElement, band: 3, "band_3");
    }

    // An unknown parameter-name must not fall back to band_1, which is a different physical
    // quantity than the client asked for. OGC API - EDR /req/edr/parameter-name-response requires
    // the value to come from the collection's enumerated parameter list and that only the listed
    // parameters be returned, so an unknown name is an invalid query-parameter value.
    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_UnknownParameterName_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&parameter-name=temperature");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        doc.RootElement.GetProperty("title").GetString().Should().Be("Bad Request");
        var detail = doc.RootElement.GetProperty("detail").GetString();
        detail.Should().Contain("parameter-name").And.Contain("temperature").And.Contain("band_1");

        // The rejected quantity must never leak through as substituted band data.
        content.Should().NotContain("\"ranges\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_Cube_UnknownParameterName_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-122.5,37.7,-122.3,37.9&parameter-name=temperature");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        doc.RootElement.GetProperty("detail").GetString().Should().Contain("temperature");
        content.Should().NotContain("\"ranges\"");
    }

    // Mixed valid + unknown names are rejected too (documented deterministic choice): a
    // silently narrowed selection is indistinguishable from a complete result to the client.
    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_MixedValidAndUnknownParameterNames_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&parameter-name=band_1,temperature");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);

        using var doc = JsonDocument.Parse(content);
        var detail = doc.RootElement.GetProperty("detail").GetString();
        detail.Should().Contain("temperature");
        // Only the unknown name is reported as offending; the valid one is not.
        detail.Should().NotContain("offer: band_1");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_Cube_MixedValidAndUnknownParameterNames_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-122.5,37.7,-122.3,37.9&parameter-name=band_1,temperature");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(400);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}")]
    public async Task Edr_UnknownCollection_Returns404()
    {
        var response = await _fixture.Client.GetAsync("/edr/collections/9999999/position?coords=POINT(-122.4 37.8)");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata, Operations.Query, Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections")]
    [Endpoint("GET /edr/collections/{collectionId}")]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_WebMercatorRaster_AdvertisesCrs84ExtentAndGatesPositionInCrs84()
    {
        // RasterInfo.Extent uses the storage SRID. For an EPSG:3857 raster, derive the
        // expected CRS84 bbox independently using the spherical inverse Mercator formula.
        const double minX = -13637750;
        const double minY = 4539250;
        const double maxX = -13614250;
        const double maxY = 4560250;
        UsePrimaryRaster(CreateRasterInfo() with
        {
            Srid = 3857,
            GeoTransform = [minX, 367.1875, 0, maxY, 0, -328.125],
            Extent = new RasterExtent { XMin = minX, YMin = minY, XMax = maxX, YMax = maxY, Srid = 3857 }
        });

        // The advertised box is the reprojected extent grown outward by the extent margin.
        var margin = OgcExtentTransformer.ReprojectedExtentMarginDegrees;
        var (minLon, minLat) = InverseWebMercator(minX, minY);
        var (maxLon, maxLat) = InverseWebMercator(maxX, maxY);
        (minLon, minLat, maxLon, maxLat) = (minLon - margin, minLat - margin, maxLon + margin, maxLat + margin);

        using (var collectionDoc = await GetJsonAsync($"/edr/collections/{WebAppFixture.TestLayerId}"))
        {
            AssertCrs84Bbox(collectionDoc.RootElement, minLon, minLat, maxLon, maxLat);
        }

        using (var collectionsDoc = await GetJsonAsync("/edr/collections"))
        {
            AssertCrs84Bbox(collectionsDoc.RootElement.GetProperty("collections")[0], minLon, minLat, maxLon, maxLat);
        }

        using (var positionDoc = await GetJsonAsync(
                   $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)"))
        {
            positionDoc.RootElement.GetProperty("ranges").GetProperty("band_1").GetProperty("values")
                .EnumerateArray().First().GetDouble()
                .Should().BeApproximately(ExpectedBandValue(1, -122.4, 37.8), 1e-6);
        }

        await _rasterStore.Received().IdentifyAsync(
            WebAppFixture.TestLayerId,
            TestRasterId,
            -122.4,
            37.8,
            4326,
            null,
            Arg.Any<CancellationToken>());

        // A lon/lat outside the CRS84 extent (Sacramento) is still rejected.
        var outside = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-121.5 38.6)");
        outside.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata, Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}")]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_UtmRaster_AdvertisesCrs84ExtentAndAcceptsLonLatPosition()
    {
        // A CRS the in-memory transformer does not cover: a UTM zone 10N (EPSG:32610)
        // raster around San Francisco reprojects through the coordinate transform service.
        UsePrimaryRaster(CreateRasterInfo() with
        {
            Srid = 32610,
            GeoTransform = [540000, 312.5, 0, 4190000, 0, -312.5],
            Extent = new RasterExtent { XMin = 540000, YMin = 4170000, XMax = 560000, YMax = 4190000, Srid = 32610 }
        });

        using (var collectionDoc = await GetJsonAsync($"/edr/collections/{WebAppFixture.TestLayerId}"))
        {
            var spatial = collectionDoc.RootElement.GetProperty("extent").GetProperty("spatial");
            spatial.GetProperty("crs").GetString().Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
            var bbox = spatial.GetProperty("bbox")[0].EnumerateArray().Select(v => v.GetDouble()).ToArray();

            // Zone 10N is centred on -123 degrees; eastings 540-560 km near 37.8N sit between
            // roughly -122.55 and -122.32 degrees longitude, northings 4170-4190 km between 37.67N
            // and 37.86N. The bounds must be degrees bracketing the city, never metres.
            bbox[0].Should().BeInRange(-122.6, -122.4);
            bbox[1].Should().BeInRange(37.6, 37.8);
            bbox[2].Should().BeInRange(-122.4, -122.2);
            bbox[3].Should().BeInRange(37.8, 37.95);
        }

        using var positionDoc = await GetJsonAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)");
        positionDoc.RootElement.GetProperty("ranges").GetProperty("band_1").GetProperty("values")
            .EnumerateArray().First().GetDouble()
            .Should().BeApproximately(ExpectedBandValue(1, -122.4, 37.8), 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Query, Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_PositionAndCube_FormatOutsideOutputFormats_Returns400()
    {
        // The collection advertises output_formats=[CoverageJSON]. OGC API - Common Part 1
        // (8.1.3) maps any other `f` value to 400 instead of a CoverageJSON 200.
        var position = $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)";
        var cube = $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-122.5,37.7,-122.3,37.9&resolution-x=1";
        foreach (var format in new[] { "csv", "GeoJSON", "netcdf" })
        {
            var positionResponse = await _fixture.Client.GetAsync($"{position}&f={format}");
            positionResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"position f={format}");
            (await positionResponse.Content.ReadAsStringAsync()).Should().Contain("CoverageJSON");

            var cubeResponse = await _fixture.Client.GetAsync($"{cube}&f={format}");
            cubeResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"cube f={format}");
        }

        await _rasterStore.DidNotReceive().IdentifyAsync(
            Arg.Any<int>(),
            Arg.Any<long>(),
            Arg.Any<double>(),
            Arg.Any<double>(),
            Arg.Any<int?>(),
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());

        var advertised = await _fixture.Client.GetAsync($"{position}&f=CoverageJSON");
        advertised.StatusCode.Should().Be(HttpStatusCode.OK, await advertised.Content.ReadAsStringAsync());
        advertised.Content.Headers.ContentType?.MediaType.Should().Be("application/prs.coverage+json");

        using var legacyAcceptRequest = new HttpRequestMessage(HttpMethod.Get, position);
        legacyAcceptRequest.Headers.TryAddWithoutValidation("Accept", "application/prs.coveragejson+json");
        var legacyAccept = await _fixture.Client.SendAsync(legacyAcceptRequest);
        legacyAccept.StatusCode.Should().Be(HttpStatusCode.OK, await legacyAccept.Content.ReadAsStringAsync());
        legacyAccept.Content.Headers.ContentType?.MediaType.Should().Be("application/prs.coverage+json");
    }

    [IntegrationTest]
    [Operation(Operations.Query, Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_PositionAndCube_CrsOutsideCollectionCrs_Returns400WithoutSampling()
    {
        // The collection advertises crs=[CRS84]. EPSG:3857 metres must not be read as
        // CRS84 degrees; they must be rejected before any pixel is sampled.
        var position = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-13625000 4550000)&crs=EPSG:3857");
        position.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await position.Content.ReadAsStringAsync()).Should().Contain("crs");

        var cube = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/cube?bbox=-13637750,4539250,-13614250,4560250&crs=EPSG:3857");
        cube.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await _rasterStore.DidNotReceive().IdentifyAsync(
            Arg.Any<int>(),
            Arg.Any<long>(),
            Arg.Any<double>(),
            Arg.Any<double>(),
            Arg.Any<int?>(),
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());

        // The advertised CRS, by code or by URI, is accepted and still sampled as lon/lat.
        foreach (var crs in new[] { "CRS84", "http://www.opengis.net/def/crs/OGC/1.3/CRS84" })
        {
            using var doc = await GetJsonAsync(
                $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords=POINT(-122.4 37.8)&crs={Uri.EscapeDataString(crs)}");
            doc.RootElement.GetProperty("domain").GetProperty("axes").GetProperty("x").GetProperty("values")[0]
                .GetDouble().Should().Be(-122.4);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_MultiPoint_ReturnsCoverageCollectionSampledAtEachPosition()
    {
        // EDR 1.1 position examples use coords=MULTIPOINT(...). The store stub derives each
        // band value from the sampled coordinate (band_1 = lon + 200, band_2 = lat), so the expected
        // values below are computed from the request coordinates, not captured from the handler.
        _rasterStore.IdentifyAsync(
                WebAppFixture.TestLayerId,
                TestRasterId,
                Arg.Any<double>(),
                Arg.Any<double>(),
                Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new PixelValueResult
            {
                X = call.ArgAt<double>(2),
                Y = call.ArgAt<double>(3),
                Srid = 4326,
                HasData = true,
                BandValues = new Dictionary<int, object?>
                {
                    [1] = call.ArgAt<double>(2) + 200.0,
                    [2] = call.ArgAt<double>(3),
                    [3] = 13.0
                }
            }));

        (double Lon, double Lat)[] positions = [(-122.4, 37.8), (-122.35, 37.75)];
        foreach (var coords in new[]
                 {
                     "MULTIPOINT((-122.4 37.8),(-122.35 37.75))",
                     "MULTIPOINT(-122.4 37.8, -122.35 37.75)"
                 })
        {
            using var doc = await GetJsonAsync(
                $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords={Uri.EscapeDataString(coords)}&parameter-name=band_1,band_2&datetime=2026-06-20T00:00:00.4Z");
            var root = doc.RootElement;
            root.GetProperty("type").GetString().Should().Be("CoverageCollection", coords);
            root.GetProperty("domainType").GetString().Should().Be("PointSeries");
            root.GetProperty("parameters").EnumerateObject().Select(p => p.Name)
                .Should().BeEquivalentTo("band_1", "band_2");

            var coverages = root.GetProperty("coverages").EnumerateArray().ToArray();
            coverages.Should().HaveCount(positions.Length);
            for (var i = 0; i < positions.Length; i++)
            {
                var (lon, lat) = positions[i];
                var domain = coverages[i].GetProperty("domain");
                domain.GetProperty("domainType").GetString().Should().Be("PointSeries");
                domain.GetProperty("axes").GetProperty("x").GetProperty("values")[0].GetDouble().Should().Be(lon);
                domain.GetProperty("axes").GetProperty("y").GetProperty("values")[0].GetDouble().Should().Be(lat);
                domain.GetProperty("axes").GetProperty("t").GetProperty("values")[0].GetString()
                    .Should().Be("2026-06-20T00:00:00.4Z");

                var ranges = coverages[i].GetProperty("ranges");
                ranges.GetProperty("band_1").GetProperty("values")[0].GetDouble()
                    .Should().BeApproximately(lon + 200.0, 1e-9);
                ranges.GetProperty("band_2").GetProperty("values")[0].GetDouble()
                    .Should().BeApproximately(lat, 1e-9);
                ranges.TryGetProperty("band_3", out _).Should().BeFalse();
            }
        }

        foreach (var (lon, lat) in positions)
        {
            await _rasterStore.Received(2).IdentifyAsync(
                WebAppFixture.TestLayerId,
                TestRasterId,
                lon,
                lat,
                4326,
                null,
                Arg.Any<CancellationToken>());
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    public async Task Edr_Position_MultiPointWithMemberOutsideExtent_Returns400()
    {
        var inside = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords={Uri.EscapeDataString("MULTIPOINT((-122.4 37.8),(0 0))")}");
        inside.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await inside.Content.ReadAsStringAsync()).Should().Contain("outside the collection spatial extent");

        var malformed = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords={Uri.EscapeDataString("MULTIPOINT((-122.4 37.8),(-122.3))")}");
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await malformed.Content.ReadAsStringAsync()).Should().Contain("WKT POINT or MULTIPOINT");

        // A third token is only a Z ordinate when it is a number; anything else is malformed WKT,
        // never a silently truncated (x, y) position. The bare forms reach the handler's WKT parser;
        // the parenthesised form is not pure WKT, so input inspection rejects it before dispatch.
        foreach (var (coords, rejection) in new[]
                 {
                     ("MULTIPOINT(-122.4 37.8 garbage)", "WKT POINT or MULTIPOINT"),
                     ("POINT(-122.4 37.8 garbage)", "WKT POINT or MULTIPOINT"),
                     ("MULTIPOINT((-122.4 37.8 garbage),(-122.35 37.75))", "LDAP injection attempt detected")
                 })
        {
            var unparsedOrdinate = await _fixture.Client.GetAsync(
                $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords={Uri.EscapeDataString(coords)}");
            unparsedOrdinate.StatusCode.Should().Be(HttpStatusCode.BadRequest, coords);
            (await unparsedOrdinate.Content.ReadAsStringAsync()).Should().Contain(rejection, coords);
        }

        // The parenthesised MULTIPOINT form is exempt from LDAP inspection only while it is pure WKT;
        // filter syntax smuggled into coords is still rejected before the handler runs.
        var filter = await _fixture.Client.GetAsync(
            $"/edr/collections/{WebAppFixture.TestLayerId}/position?coords={Uri.EscapeDataString("MULTIPOINT((-122.4 37.8))(|(uid=*))")}");
        filter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await filter.Content.ReadAsStringAsync()).Should().Contain("LDAP injection attempt detected");
    }

    private void UsePrimaryRaster(RasterInfo raster)
    {
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(raster));
    }

    private static (double Lon, double Lat) InverseWebMercator(double x, double y)
    {
        const double earthRadius = 6378137.0;
        return (
            x / earthRadius * 180.0 / Math.PI,
            (2.0 * Math.Atan(Math.Exp(y / earthRadius)) - Math.PI / 2.0) * 180.0 / Math.PI);
    }

    private static void AssertCrs84Bbox(JsonElement collection, double minLon, double minLat, double maxLon, double maxLat)
    {
        var spatial = collection.GetProperty("extent").GetProperty("spatial");
        spatial.GetProperty("crs").GetString().Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
        var bbox = spatial.GetProperty("bbox")[0].EnumerateArray().Select(v => v.GetDouble()).ToArray();
        bbox.Should().HaveCount(4);
        bbox[0].Should().BeApproximately(minLon, 1e-9);
        bbox[1].Should().BeApproximately(minLat, 1e-9);
        bbox[2].Should().BeApproximately(maxLon, 1e-9);
        bbox[3].Should().BeApproximately(maxLat, 1e-9);
    }

    private async Task<JsonDocument> GetJsonAsync(string uri)
    {
        var response = await _fixture.Client.GetAsync(uri);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return JsonDocument.Parse(content);
    }

    private static void ConfigureRasterStore(IRasterStore rasterStore)
    {
        var raster = CreateRasterInfo();

        rasterStore.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(null));
        rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(raster));

        rasterStore.GetExtentAsync(WebAppFixture.TestLayerId, TestRasterId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterExtent?>(raster.Extent));

        // The sample is a function of the requested coordinate, not a constant.
        // A constant made every value assertion a tautology — the suite passed for
        // POINT(0 0), for transposed lat/lon and for a handler that ignored `coords`
        // entirely. ExpectedBandValue weights x and y differently, so a transposition,
        // a datum shift or an off-by-one-pixel read all change the answer.
        rasterStore.IdentifyAsync(
                WebAppFixture.TestLayerId,
                TestRasterId,
                Arg.Any<double>(),
                Arg.Any<double>(),
                Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var x = call.ArgAt<double>(2);
                var y = call.ArgAt<double>(3);
                return Task.FromResult(new PixelValueResult
                {
                    X = x,
                    Y = y,
                    Srid = 4326,
                    HasData = true,
                    BandValues = new Dictionary<int, object?>
                    {
                        [1] = ExpectedBandValue(1, x, y),
                        [2] = ExpectedBandValue(2, x, y),
                        [3] = ExpectedBandValue(3, x, y)
                    }
                });
            });
    }

    internal static double ExpectedBandValue(int band, double x, double y)
        => (band * 1000.0) + (Math.Round(x, 6) * 10.0) + Math.Round(y, 6);

    private static void AssertCubeValuesDerivedFromDomain(
        JsonElement root,
        int band,
        string parameterName)
    {
        var axes = root.GetProperty("domain").GetProperty("axes");
        var xValues = axes.GetProperty("x").GetProperty("values").EnumerateArray()
            .Select(value => value.GetDouble()).ToArray();
        var yValues = axes.GetProperty("y").GetProperty("values").EnumerateArray()
            .Select(value => value.GetDouble()).ToArray();

        var expected = (from y in yValues
                        from x in xValues
                        select ExpectedBandValue(band, x, y))
            .ToArray();

        var range = root.GetProperty("ranges").GetProperty(parameterName);
        range.GetProperty("axisNames").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("y", "x");
        range.GetProperty("shape").EnumerateArray().Select(value => value.GetInt32())
            .Should().Equal(yValues.Length, xValues.Length);

        // Preserve row-major order: sorting hides a transposed or permuted grid.
        var actual = range.GetProperty("values")
            .EnumerateArray()
            .Select(value => value.GetDouble())
            .ToArray();

        actual.Should().HaveCount(
            expected.Length,
            $"'{parameterName}' must carry one sample per advertised grid cell");

        for (var i = 0; i < expected.Length; i++)
        {
            actual[i].Should().BeApproximately(
                expected[i],
                1e-6,
                $"'{parameterName}' cell {i} must be the pixel function at its advertised grid coordinate");
        }
    }

    private static RasterInfo CreateRasterInfo()
        => new()
        {
            Id = TestRasterId,
            LayerId = WebAppFixture.TestLayerId,
            Name = "test-coverage",
            Width = 64,
            Height = 64,
            BandCount = 3,
            PixelType = "32BF",
            Srid = 4326,
            NoDataValue = -9999,
            GeoTransform = [-122.5, 0.003125, 0, 37.9, 0, -0.003125],
            Extent = new RasterExtent { XMin = -122.5, YMin = 37.7, XMax = -122.3, YMax = 37.9, Srid = 4326 },
            // The position query's datetime selects this acquisition instant: it carries
            // sub-second precision, which the t-axis must echo exactly, and differs from CreatedAt
            // so a handler reading the creation date selects nothing.
            AcquisitionDate = new DateTimeOffset(2026, 6, 20, 0, 0, 0, 400, TimeSpan.Zero),
            CreatedAt = DateTimeOffset.UtcNow
        };
}
