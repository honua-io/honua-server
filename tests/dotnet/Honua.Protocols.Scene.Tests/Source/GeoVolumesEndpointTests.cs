// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Features.Protocols.Scene.GeoVolumesSceneHosts;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiGeoVolumes)]
public sealed class GeoVolumesEndpointTests(GeoVolumesSceneHosts hosts)
    : IClassFixture<GeoVolumesSceneHosts>
{
    private const string Collections = "/ogc/geovolumes/collections";
    private const string AccessRelation = "https://www.opengis.net/def/rel/ogc/1.0/3d-geovolumes";
    private const string ConformanceClassPrefix = "https://www.opengis.net/spec/ogcapi-geovolumes-1/1.0/conf/";
    private const string I3sMediaType = "application/vnd.esri.i3s.json";

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes")]
    [Endpoint("GET /ogc/geovolumes/openapi.json")]
    [Endpoint("GET /ogc/geovolumes/conformance")]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task LandingPage_Links_ResolveAndDeclareExperimentalStatus()
    {
        using var landing = await GetJsonAsync(hosts.Community, "/ogc/geovolumes");

        landing.RootElement.GetProperty("description").GetString().Should().Contain("Experimental").And.Contain("22-029");
        var links = Links(landing.RootElement);
        links.Select(link => link.Rel).Should().Contain(["self", "service-desc", "conformance", "data"]);
        foreach (var link in links)
        {
            using var response = await hosts.Community.GetAsync(link.Href);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} is advertised", link.Href);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/openapi.json")]
    public async Task ApiDefinition_Paths_MatchMappedRoutes()
    {
        using var document = await GetJsonAsync(hosts.Community, "/ogc/geovolumes/openapi.json");

        var documented = document.RootElement.GetProperty("paths").EnumerateObject()
            .Select(path => ("/ogc/geovolumes" + path.Name).TrimEnd('/'));
        var mapped = EndpointRegistry.All
            .Where(endpoint => endpoint.Path.StartsWith("/ogc/geovolumes", StringComparison.Ordinal))
            .Select(endpoint => endpoint.Path);

        documented.Should().BeEquivalentTo(mapped);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/openapi.json")]
    public async Task ApiDefinition_SchemasAndParameters_MatchContract()
    {
        using var document = await GetJsonAsync(hosts.Community, "/ogc/geovolumes/openapi.json");
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");

        foreach (var name in new[] { "link", "landingPage", "conformance", "spatialExtent", "extent", "collection", "collections", "exception" })
        {
            schemas.TryGetProperty(name, out _).Should().BeTrue("OpenAPI must define schema {0}", name);
        }

        var collectionParams = document.RootElement
            .GetProperty("paths")
            .GetProperty("/collections/{collectionId}")
            .GetProperty("get")
            .GetProperty("parameters")
            .EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString());
        collectionParams.Should().NotContain("bbox");

        var collectionsParams = document.RootElement
            .GetProperty("paths")
            .GetProperty("/collections")
            .GetProperty("get")
            .GetProperty("parameters")
            .EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString());
        collectionsParams.Should().Contain("bbox-crs");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/conformance")]
    public async Task Conformance_ClaimsCoreOas30AndThreeDTilesOnly()
    {
        using var document = await GetJsonAsync(hosts.Enterprise, "/ogc/geovolumes/conformance");

        document.RootElement.GetProperty("conformsTo").EnumerateArray().Select(uri => uri.GetString())
            .Should().BeEquivalentTo(
                "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/core",
                "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/landing-page",
                "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/json",
                "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/html",
                "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/oas30",
                "http://www.opengis.net/spec/ogcapi-common-2/1.0/conf/collections",
                ConformanceClassPrefix + "core",
                ConformanceClassPrefix + "3d-tiles");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    public async Task Collection_HostedScene_HasThreeDimensionalExtentAndWorkingTilesetLink()
    {
        using var document = await GetJsonAsync(hosts.Community, $"/ogc/geovolumes/collections/{Tower}");
        var collection = document.RootElement;

        collection.GetProperty("id").GetString().Should().Be(Tower);
        collection.GetProperty("collectionType").GetString().Should().Be("3d-container");
        var spatial = collection.GetProperty("extent").GetProperty("spatial");
        spatial.GetProperty("crs").GetString().Should().Be("http://www.opengis.net/def/crs/OGC/0/CRS84h");
        spatial.GetProperty("bbox")[0].EnumerateArray().Select(value => value.GetDouble())
            .Should().Equal(10, 50, 5, 11, 51, 95.5);

        var links = Links(collection);
        links.Single(link => link.Rel == "self").Href.Should().EndWith($"{Collections}/{Tower}");
        var access = links.Single(link => link.Rel == AccessRelation);
        access.Type.Should().Be("application/json");
        using var tileset = await GetJsonAsync(hosts.Community, access.Href);
        tileset.RootElement.GetProperty("asset").GetProperty("version").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    public async Task Collection_Html_SelfIsHtmlAndTilesetLinkKeepsItsEncoding()
    {
        var url = $"{Collections}/{Tower}?f=html";
        using var response = await hosts.Community.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        using var document = await GetHtmlEmbeddedJsonAsync(hosts.Community, url);

        var links = Links(document.RootElement);
        var self = links.Single(link => link.Rel == "self");
        self.Type.Should().Be("text/html");
        self.Href.Should().Contain("f=html");
        links.Should().ContainSingle(link => link.Rel == "alternate" && link.Type == "application/json");
        var tilesetHref = links.Single(link => link.Rel == AccessRelation).Href;
        body.Should().Contain($"href=\"{WebUtility.HtmlEncode(tilesetHref)}\"", "a tileset has no HTML rendition");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task ListCollections_Anonymous_ContainsOnlyReadableRepresentableScenes()
    {
        var ids = await ListIdsAsync(hosts.Community, "?limit=1000");

        ids.Should().Contain([Tower, PointCloud, Pacific]);
        ids.Should().NotContain([Restricted, WithoutHeights, Copc, ProOnly, Inactive]);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    public async Task Collection_UnknownInactiveOrNotRepresentable_ReturnsNotFound()
    {
        foreach (var id in new[] { "gv-unknown", Inactive, WithoutHeights, Copc, ProOnly })
        {
            using var response = await hosts.Community.GetAsync($"{Collections}/{id}");
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, "{0} is not a 3D GeoVolume", id);
        }
    }

    [IntegrationTheory]
    [Operation(Operations.SpatialQuery)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    [InlineData("10.2,50.2,10.4,50.4", true)]
    [InlineData("20,50,21,51", false)]
    [InlineData("11,51,12,52", true)]
    [InlineData("10,50,95.5,11,51,200", true)]
    [InlineData("10,50,96,11,51,200", false)]
    public async Task ListCollections_Bbox_SelectsIntersectingVolumes(string bbox, bool matchesTower)
    {
        var ids = await ListIdsAsync(hosts.Community, $"?limit=1000&bbox={bbox}");

        ids.Contains(Tower).Should().Be(matchesTower);
        ids.Should().NotContain(Pacific);
    }

    [IntegrationTest]
    [Operation(Operations.SpatialQuery)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task ListCollections_AntimeridianBbox_SelectsVolumesNearTheAntimeridian()
        => (await ListIdsAsync(hosts.Community, "?limit=1000&bbox=170,-40,-170,-10"))
            .Should().Contain(Pacific).And.NotContain(Tower);

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    [InlineData("?bbox=1,2,3")]
    [InlineData("?bbox=a,b,c,d")]
    [InlineData("?bbox=0,50,10,40")]
    [InlineData("?bbox=0,0,9,10,10,1")]
    [InlineData("?bbox=-181,0,10,10")]
    [InlineData("?bbox=NaN,0,10,10")]
    [InlineData("?limit=0")]
    [InlineData("?limit=abc")]
    [InlineData("?offset=-1")]
    [InlineData("?f=xml")]
    [InlineData("?datetime=2026-01-01T00:00:00Z")]
    public async Task ListCollections_InvalidParameter_ReturnsBadRequest(string query)
    {
        using var response = await hosts.Community.GetAsync(Collections + query);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    public async Task Collection_UnsupportedQueryParameters_ReturnBadRequest()
    {
        using var bbox = await hosts.Community.GetAsync($"{Collections}/{Tower}?f=json&bbox=100,0,0,101,1,10");
        using var malformed = await hosts.Community.GetAsync($"{Collections}/{Tower}?bbox=1,2");
        using var unknown = await hosts.Community.GetAsync($"{Collections}/{Tower}?limit=1");

        bbox.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    [InlineData("?bbox=10,50,11,51&bbox-crs=http://www.opengis.net/def/crs/OGC/1.3/CRS84", HttpStatusCode.OK)]
    [InlineData("?bbox=10,50,0,11,51,100&bbox-crs=http://www.opengis.net/def/crs/OGC/0/CRS84h", HttpStatusCode.OK)]
    [InlineData("?bbox=10,50,0,11,51,100&bbox-crs=http://www.opengis.net/def/crs/OGC/1.3/CRS84", HttpStatusCode.BadRequest)]
    [InlineData("?bbox=10,50,11,51&bbox-crs=http://www.opengis.net/def/crs/EPSG/0/3857", HttpStatusCode.BadRequest)]
    public async Task ListCollections_BboxCrs_ValidatesSupportedCrs(string query, HttpStatusCode expected)
    {
        using var response = await hosts.Community.GetAsync(Collections + query);

        response.StatusCode.Should().Be(expected);
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes")]
    [Endpoint("GET /ogc/geovolumes/openapi.json")]
    [Endpoint("GET /ogc/geovolumes/conformance")]
    [Endpoint("GET /ogc/geovolumes/collections")]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    [InlineData("/ogc/geovolumes", "text/xml")]
    [InlineData("/ogc/geovolumes/openapi.json", "text/xml")]
    [InlineData("/ogc/geovolumes/openapi.json", "image/png")]
    [InlineData("/ogc/geovolumes/conformance", "text/xml")]
    [InlineData(Collections, "text/xml")]
    [InlineData(Collections + "/" + Tower, "text/xml")]
    public async Task Endpoints_UnsupportedAcceptHeader_ReturnNotAcceptable(string path, string mediaType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd(mediaType);

        using var response = await hosts.Community.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task ListCollections_Paging_WalksEveryMatchOnceAndKeepsTheFilterAndFormat()
    {
        const string Filter = "bbox=10,50,11,51";
        using var first = await GetJsonAsync(hosts.Community, $"{Collections}?{Filter}&limit=1");
        var next = Links(first.RootElement).Single(link => link.Rel == "next");
        using var second = await GetJsonAsync(hosts.Community, next.Href);
        using var htmlPage = await GetHtmlEmbeddedJsonAsync(hosts.Community, $"{Collections}?{Filter}&limit=1&f=html");
        var htmlNext = Links(htmlPage.RootElement).Single(link => link.Rel == "next");

        first.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        first.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);
        Ids(first.RootElement).Concat(Ids(second.RootElement)).Should().Equal(Tower, PointCloud);
        Links(second.RootElement).Should().ContainSingle(link => link.Rel == "prev")
            .Which.Type.Should().Be("application/json");
        Links(second.RootElement).Select(link => link.Rel).Should().NotContain("next");
        next.Type.Should().Be("application/json");
        htmlNext.Type.Should().Be("text/html");
        htmlNext.Href.Should().Contain("f=html");
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    public async Task RestrictedScene_IsVisibleOnlyToItsRole()
    {
        const string Query = "?bbox=10,50,11,51";

        (await ListIdsAsync(hosts.Community, Query)).Should().NotContain(Restricted);
        (await ListIdsAsync(hosts.OtherUser, Query)).Should().NotContain(Restricted);
        (await ListIdsAsync(hosts.Reader, Query)).Should().Contain(Restricted);

        (await StatusOfAsync(hosts.Community, Restricted)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusOfAsync(hosts.OtherUser, Restricted)).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(hosts.Reader, Restricted)).Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task I3sLink_AppearsOnlyWhenTheEntitlementIsActive()
    {
        using var enterprise = await GetJsonAsync(hosts.Enterprise, $"{Collections}/{Tower}");
        using var community = await GetJsonAsync(hosts.Community, $"{Collections}/{Tower}");

        var i3sUrl = Links(enterprise.RootElement)
            .Single(link => link.Rel == AccessRelation && link.Type == I3sMediaType).Href;
        Links(community.RootElement).Should().NotContain(link => link.Type == I3sMediaType);

        using var entitled = await hosts.Enterprise.GetAsync(i3sUrl);
        using var unentitled = await hosts.Community.GetAsync(i3sUrl);
        entitled.StatusCode.Should().Be(HttpStatusCode.OK);
        unentitled.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections/{collectionId}")]
    public async Task EnterpriseHost_AppliesEditionGateAndOmitsI3sForPointClouds()
    {
        using var pointCloud = await GetJsonAsync(hosts.Enterprise, $"{Collections}/{PointCloud}");

        Links(pointCloud.RootElement).Should().ContainSingle(link => link.Rel == AccessRelation)
            .Which.Type.Should().Be("application/json");
        (await StatusOfAsync(hosts.Enterprise, ProOnly)).Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task ListCollections_Negotiation_ServesHtmlAndRefusesUnsupportedTypes()
    {
        using var html = await hosts.Community.GetAsync($"{Collections}?f=html");
        using var request = new HttpRequestMessage(HttpMethod.Get, Collections);
        request.Headers.Accept.ParseAdd("image/png");
        using var unsupported = await hosts.Community.SendAsync(request);

        html.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        unsupported.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task ListCollections_Response_IsNeverStoredBySharedCaches()
    {
        using var response = await hosts.Community.GetAsync(Collections);

        response.Headers.CacheControl!.ToString().Should().Contain("private").And.Contain("no-store");
    }

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient client, string sceneId)
    {
        using var response = await client.GetAsync($"{Collections}/{sceneId}");
        return response.StatusCode;
    }

    private static async Task<string[]> ListIdsAsync(HttpClient client, string query)
    {
        using var document = await GetJsonAsync(client, Collections + query);
        return Ids(document.RootElement);
    }

    private static string[] Ids(JsonElement collections)
        => collections.GetProperty("collections").EnumerateArray()
            .Select(collection => collection.GetProperty("id").GetString()!)
            .ToArray();

    private static AdvertisedLink[] Links(JsonElement resource)
        => resource.GetProperty("links").EnumerateArray()
            .Select(link => new AdvertisedLink(
                link.GetProperty("rel").GetString()!,
                link.GetProperty("href").GetString()!,
                link.GetProperty("type").GetString()!))
            .ToArray();

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private static async Task<JsonDocument> GetHtmlEmbeddedJsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        const string Start = "<pre><code>";
        var start = body.IndexOf(Start, StringComparison.Ordinal) + Start.Length;
        var end = body.IndexOf("</code></pre>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(WebUtility.HtmlDecode(body[start..end]));
    }

    private sealed record AdvertisedLink(string Rel, string Href, string Type);
}
