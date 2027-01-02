// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Web;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.UnitTests.Features.Geoprocessing;

public sealed class DagSourceReaderPagingAndCrsTests
{
    [UnitTest]
    public async Task Wfs_RequestsCrs84SrsName()
    {
        var page = """{"type":"FeatureCollection","features":[]}""";
        var capturedUrls = new List<string>();
        var reader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(page, capturedUrls)),
            NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 10,
        }));

        features.Should().BeEmpty();
        capturedUrls[0].Should().Contain("srsName=urn%3Aogc%3Adef%3Acrs%3AOGC%3A1.3%3ACRS84");
    }

    [UnitTest]
    public async Task Wfs_PreservesExistingServiceUrlQueryParameters()
    {
        var page = """{"type":"FeatureCollection","features":[]}""";
        var capturedUrls = new List<string>();
        var reader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(page, capturedUrls)),
            NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs?SERVICE=WFS&REQUEST=GetCapabilities&map=parcels.map&api_key=abc%2B1",
            CollectionId = "topp:states",
            PageSize = 10,
        }));

        features.Should().BeEmpty();
        var requestUri = new Uri(capturedUrls.Should().ContainSingle().Subject);
        var queryPairs = requestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        requestUri.AbsolutePath.Should().Be("/wfs");
        queryPairs.Should().Contain("map=parcels.map")
            .And.Contain("api_key=abc%2B1")
            .And.Contain("service=WFS")
            .And.Contain("request=GetFeature")
            .And.Contain("typeNames=topp%3Astates");
        queryPairs.Count(p => p.StartsWith("service=", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
        queryPairs.Count(p => p.StartsWith("request=", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    [UnitTest]
    public async Task WfsAndOgcFeatures_NonFeatureCollectionResponse_ThrowsIncompleteRead()
    {
        const string nonFeatureCollection = """{"title":"Service Landing Page","links":[]}""";
        var wfsReader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(nonFeatureCollection)),
            NullLogger<WfsDagSource>.Instance);
        var ogcReader = new OgcFeaturesDagSource(
            new HttpClient(new StaticJsonHandler(nonFeatureCollection)),
            NullLogger<OgcFeaturesDagSource>.Instance);

        var wfsAct = async () => await CollectAsync(wfsReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
        }));
        var ogcAct = async () => await CollectAsync(ogcReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "parcels",
        }));

        await wfsAct.Should().ThrowAsync<DagSourceIncompleteReadException>();
        await ogcAct.Should().ThrowAsync<DagSourceIncompleteReadException>();
    }

    [UnitTest]
    public async Task Wfs_BboxWithoutCrs_AppendsCrs84FifthElement()
    {
        var page = """{"type":"FeatureCollection","features":[]}""";
        var capturedUrls = new List<string>();
        var reader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(page, capturedUrls)),
            NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            Bbox = "-122.5,37.7,-122.3,37.8",
            PageSize = 10,
        }));

        features.Should().BeEmpty();
        var query = HttpUtility.ParseQueryString(new Uri(capturedUrls[0]).Query);
        query["bbox"].Should().Be("-122.5,37.7,-122.3,37.8,urn:ogc:def:crs:OGC:1.3:CRS84");
    }

    [UnitTest]
    public async Task Wfs_BboxWithExplicitCrs_PreservesCallerCrsToken()
    {
        var page = """{"type":"FeatureCollection","features":[]}""";
        var capturedUrls = new List<string>();
        var reader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(page, capturedUrls)),
            NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            Bbox = "500000,4500000,510000,4510000,EPSG:32610",
            PageSize = 10,
        }));

        features.Should().BeEmpty();
        var query = HttpUtility.ParseQueryString(new Uri(capturedUrls[0]).Query);
        query["bbox"].Should().Be("500000,4500000,510000,4510000,EPSG:32610");
    }

    [UnitTest]
    public async Task Wfs_ThrowsWhenMaxPagesReached()
    {
        var page1 = """
        {"type":"FeatureCollection","numberMatched":3,"features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}
        ]}
        """;
        var reader = new WfsDagSource(
            new HttpClient(new StaticJsonHandler(page1)),
            NullLogger<WfsDagSource>.Instance);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 1,
            MaxPages = 1,
        }));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*maxPages=1*");
    }

    [UnitTest]
    public async Task OgcFeatures_ThrowsWhenMaxPagesReachedOrFirstFeatureRepeats()
    {
        var page1 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"id":1}}
        ],"links":[{"rel":"next","href":"https://example.com/page2"}]}
        """;
        var capReader = new OgcFeaturesDagSource(
            new HttpClient(new StaticJsonHandler(page1)),
            NullLogger<OgcFeaturesDagSource>.Instance);

        var capAct = async () => await CollectAsync(capReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "buildings",
            PageSize = 1,
            MaxPages = 1,
        }));
        await capAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*maxPages=1*");

        var repeatReader = new OgcFeaturesDagSource(
            new HttpClient(new StaticJsonHandler(page1)),
            NullLogger<OgcFeaturesDagSource>.Instance);
        var repeatAct = async () => await CollectAsync(repeatReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "buildings",
            PageSize = 1,
        }));
        await repeatAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*repeated the first feature*");
    }

    [UnitTest]
    public async Task GeoServicesFeatureServer_ThrowsWhenMaxPagesReached()
    {
        var page1 = """
        {"exceededTransferLimit":true,"features":[
          {"geometry":{"x":1,"y":2},"attributes":{"OBJECTID":1}}
        ]}
        """;
        var reader = CreateFeatureServerReader(new StaticJsonHandler(page1));

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/rest/services/test/FeatureServer",
            GeoServicesLayerId = 0,
            PageSize = 1,
            MaxPages = 1,
        }));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*maxPages=1*");
    }

    [UnitTheory]
    [InlineData(""","exceededTransferLimit":false""")]
    [InlineData("")]
    public async Task GeoServicesFeatureServer_ReadsCompleteResultThatExactlyFillsMaxPages(string transferLimitMember)
    {
        var lastPage = """{"features":[{"geometry":{"x":1,"y":2},"attributes":{"OBJECTID":1}}]"""
            + transferLimitMember + "}";
        var reader = CreateFeatureServerReader(new PagedJsonHandler(lastPage, """{"features":[]}"""));

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/rest/services/test/FeatureServer",
            GeoServicesLayerId = 0,
            PageSize = 1,
            MaxPages = 1,
        }));

        features.Should().ContainSingle();
    }

    [UnitTest]
    public async Task Wfs_ReadsCompleteResultWithoutNumberMatchedThatExactlyFillsMaxPages()
    {
        var reader = new WfsDagSource(
            new HttpClient(new PagedJsonHandler(
                """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":null,"properties":{"gid":1}}]}""",
                """{"type":"FeatureCollection","features":[]}""")),
            NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 1,
            MaxPages = 1,
        }));

        features.Should().ContainSingle();
    }

    private static GeoServicesFeatureServerDagSource CreateFeatureServerReader(HttpMessageHandler handler)
        => new(
            new GeoServicesRestClient(
                new HttpClient(handler),
                NullLogger<GeoServicesRestClient>.Instance,
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") })),
            NullLogger<GeoServicesFeatureServerDagSource>.Instance);

    [UnitTheory]
    [InlineData("EPSG:3857", 3857)]
    [InlineData("urn:ogc:def:crs:EPSG::32610", 32610)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326)]
    public void GeoJsonPageReader_ParsesTopLevelCrsOntoFeatures(string crsName, int expectedSrid)
    {
        var body = "{\"type\":\"FeatureCollection\",\"crs\":{\"type\":\"name\",\"properties\":{\"name\":\""
            + crsName
            + "\"}},\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[500000,4500000]},\"properties\":{\"a\":1}}]}";

        var page = GeoJsonPageReader.ParsePage(body);

        page.Features.Should().ContainSingle();
        page.Features[0].Srid.Should().Be(expectedSrid);
    }

    private static async Task<List<DagSourceFeature>> CollectAsync(IAsyncEnumerable<DagSourceFeature> stream)
    {
        var result = new List<DagSourceFeature>();
        await foreach (var item in stream)
        {
            result.Add(item);
        }

        return result;
    }

    private sealed class StaticJsonHandler(string body, List<string>? capturedUrls = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            capturedUrls?.Add(request.RequestUri!.ToString());
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class PagedJsonHandler(params string[] pages) : HttpMessageHandler
    {
        private int _requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pages[_requestCount++], Encoding.UTF8, "application/json"),
            });
    }
}
