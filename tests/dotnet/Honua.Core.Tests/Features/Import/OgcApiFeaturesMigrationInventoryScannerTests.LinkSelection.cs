// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcApiFeaturesMigrationInventoryScannerTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_ServiceUrlWithoutTrailingSlash_ResolvesRelativeLinksAgainstServiceDirectory()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://host/ogc/features",
            Title = "Relative Link OGC API Features",
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "roads",
                    Links =
                    [
                        Link("items", "collections/roads/items", "application/geo+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "collections/roads/items?offset=10&limit=10", "application/geo+json")
                    ],
                    ItemEncodings = ["application/geo+json"]
                }
            ]
        });

        var pagination = artifact.ExternalDependencies.Should()
            .ContainSingle(dependency => dependency.DependencyType == "pagination")
            .Subject;
        pagination.Address.Should().Be("https://host/ogc/features/collections/roads/items");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_HtmlLinksSortBeforeJsonLinks_SelectsJsonDataAndItemsLinks()
    {
        using var handler = new HtmlBeforeJsonLinksHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://demo.example")
        };
        var scanner = new OgcApiFeaturesMigrationScanner(
            httpClient,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            TimeoutSeconds = 5
        });

        artifact.ScanCompleteness.MissingArtifacts.Should().BeEquivalentTo("queryables:roads", "schema:roads");
        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Id.Should().Be("collection:roads");
        resource.GeometryType.Should().Be("Point");
        resource.FeatureCount.Should().Be(5);
        artifact.ExternalDependencies.Should().Contain(dependency => dependency.DependencyType == "pagination");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_UntypedDataLinkBesideTypedCollectionLink_ReadsTheCollectionList()
    {
        using var handler = new UntypedDataLinkHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://demo.example")
        };
        var scanner = new OgcApiFeaturesMigrationScanner(
            httpClient,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            TimeoutSeconds = 5
        });

        artifact.Resources.Select(resource => resource.Id).Should().Equal("collection:parcels", "collection:roads");
    }

    private sealed class UntypedDataLinkHandler : HttpMessageHandler
    {
        private static readonly Dictionary<string, string> Responses = new(StringComparer.Ordinal)
        {
            ["/ogcapi/"] = """
                {
                  "title": "Untyped Links API",
                  "links": [
                    { "rel": "data", "href": "https://demo.example/ogcapi/collections" },
                    { "rel": "item", "href": "https://demo.example/ogcapi/collections/roads", "type": "application/json" }
                  ]
                }
                """,
            ["/ogcapi/collections"] = """{ "collections": [ { "id": "parcels" }, { "id": "roads" } ] }""",
            ["/ogcapi/collections/roads"] = """{ "id": "roads" }"""
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var found = Responses.TryGetValue(request.RequestUri!.PathAndQuery, out var body);
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(
                found ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent(body ?? "{}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class HtmlBeforeJsonLinksHandler : HttpMessageHandler
    {
        private static readonly Dictionary<string, (string MediaType, string Body)> Responses = new(StringComparer.Ordinal)
        {
            ["/ogcapi/"] = ("application/json", """
                {
                  "title": "Media Type Preference API",
                  "links": [
                    { "rel": "data", "href": "https://demo.example/ogcapi/collections?f=html", "type": "text/html" },
                    { "rel": "data", "href": "https://demo.example/ogcapi/collections?f=json", "type": "application/json" },
                    { "rel": "conformance", "href": "https://demo.example/ogcapi/conformance?f=html", "type": "text/html" },
                    { "rel": "conformance", "href": "https://demo.example/ogcapi/conformance?f=json", "type": "application/json" }
                  ]
                }
                """),
            ["/ogcapi/conformance?f=json"] = ("application/json", """
                { "conformsTo": ["http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core"] }
                """),
            ["/ogcapi/collections?f=html"] = ("text/html", "<html><body>collections</body></html>"),
            ["/ogcapi/collections?f=json"] = ("application/json", """
                {
                  "collections": [
                    {
                      "id": "roads",
                      "title": "Roads",
                      "links": [
                        { "rel": "items", "href": "https://demo.example/ogcapi/collections/roads/items?f=html", "type": "text/html" },
                        { "rel": "items", "href": "https://demo.example/ogcapi/collections/roads/items?f=json", "type": "application/geo+json" },
                        { "rel": "items", "href": "https://demo.example/ogcapi/collections/roads/items?f=jsonld", "type": "application/ld+json" }
                      ]
                    }
                  ]
                }
                """),
            ["/ogcapi/collections/roads/items?f=html&limit=1"] = ("text/html", "<html><body>items</body></html>"),
            ["/ogcapi/collections/roads/items?f=json&limit=1"] = ("application/geo+json", """
                {
                  "type": "FeatureCollection",
                  "numberMatched": 5,
                  "links": [
                    { "rel": "next", "href": "https://demo.example/ogcapi/collections/roads/items?f=json&offset=1&limit=1", "type": "application/geo+json" }
                  ],
                  "features": [
                    {
                      "type": "Feature",
                      "id": "road.1",
                      "geometry": { "type": "Point", "coordinates": [-157.8583, 21.3069] },
                      "properties": { "name": "King" }
                    }
                  ]
                }
                """),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.PathAndQuery is { } path && Responses.TryGetValue(path, out var response))
            {
                return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(response.Body, System.Text.Encoding.UTF8, response.MediaType)
                });
            }

            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
