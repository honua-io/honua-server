// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed class OgcApiFeaturesMigrationInventoryScannerTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_WithGeoJsonCollection_ModelsOgcApiFeaturesScanFacts()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Demo OGC API Features",
            Version = "1.0",
            LandingPageLinks =
            [
                Link("service-desc", "https://demo.example/ogcapi/openapi", "application/vnd.oai.openapi+json;version=3.0"),
                Link("conformance", "https://demo.example/ogcapi/conformance", "application/json"),
                Link("data", "https://demo.example/ogcapi/collections", "application/json")
            ],
            ConformanceClasses =
            [
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
                "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables"
            ],
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "roads",
                    Title = "Roads",
                    GeometryType = "LineString",
                    FeatureCount = 125,
                    Links =
                    [
                        Link("items", "https://demo.example/ogcapi/collections/roads/items", "application/geo+json"),
                        Link("http://www.opengis.net/def/rel/ogc/1.0/queryables", "https://demo.example/ogcapi/collections/roads/queryables", "application/schema+json"),
                        Link("describedby", "https://demo.example/ogcapi/collections/roads/schema", "application/schema+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "https://demo.example/ogcapi/collections/roads/items?offset=100&limit=100", "application/geo+json")
                    ],
                    CrsDeclarations =
                    [
                        Crs("storage", "http://www.opengis.net/def/crs/OGC/1.3/CRS84"),
                        Crs("supported", "http://www.opengis.net/def/crs/EPSG/0/4326")
                    ],
                    ItemEncodings = ["application/geo+json"],
                    Fields =
                    [
                        new MigrationInventoryField
                        {
                            Name = "name",
                            Alias = "Road name",
                            FieldType = "string",
                            Nullable = false
                        }
                    ]
                }
            ]
        });

        artifact.SourceKind.Should().Be("ogc-api-features");
        artifact.Source.ServiceType.Should().Be("OGC API Features");
        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.OverallCompatibility.Level.Should().Be("compatible");

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Id.Should().Be("collection:roads");
        resource.Kind.Should().Be("ogc-api-features-collection");
        resource.FeatureCount.Should().Be(125);
        resource.Capabilities.Should().Contain([
            "ogcapi-features:items",
            "ogcapi-features:geojson-items",
            "ogcapi-features:queryables",
            "ogcapi-features:schema",
            "ogcapi-features:pagination",
            "ogcapi-features:crs"]);
        resource.SpatialReferences.Should().Contain(reference => reference.Role == "supported" && reference.Srid == 4326);
        resource.SpatialReferences.Should().Contain(reference => reference.Role == "storage" && reference.CrsUri == "http://www.opengis.net/def/crs/OGC/1.3/CRS84");
        resource.Fields.Should().ContainSingle(field => field.Name == "name" && field.Alias == "Road name");
        resource.Compatibility.Code.Should().Be(OgcApiFeaturesImportCompatibilityCodes.CollectionSource);
        artifact.FidelityClassifications.Should().Contain(record =>
            record.SourceId == resource.Id &&
            record.Category == "target-exposure" &&
            record.AutomationStatus == MigrationFidelityAutomationStatuses.Automated &&
            record.Metadata["targetProtocols"] == "OGC API Features,FeatureServer");

        var pagination = artifact.ExternalDependencies.Should()
            .ContainSingle(dependency => dependency.ResourceId == resource.Id && dependency.DependencyType == "pagination")
            .Subject;
        pagination.Address.Should().Be("https://demo.example/ogcapi/collections/roads/items");
        pagination.Metadata.Should().ContainKey("queryParameters").WhoseValue.Should().Be("limit,offset");
        resource.ExternalDependencyIds.Should().Contain(pagination.Id);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_WithNonJsonItems_MarksCollectionUnsupported()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Demo OGC API Features",
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "parcels",
                    Links =
                    [
                        Link("items", "https://demo.example/ogcapi/collections/parcels/items", "application/gml+xml"),
                        Link("queryables", "https://demo.example/ogcapi/collections/parcels/queryables", "application/schema+json"),
                        Link("describedby", "https://demo.example/ogcapi/collections/parcels/schema", "application/schema+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "https://demo.example/ogcapi/collections/parcels/items?startIndex=100", "application/gml+xml")
                    ],
                    CrsDeclarations = [Crs("storage", "http://www.opengis.net/def/crs/EPSG/0/4326")],
                    ItemEncodings = ["application/gml+xml"]
                }
            ]
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.OverallCompatibility.Level.Should().Be("incompatible");
        resource.Compatibility.Level.Should().Be("incompatible");
        resource.Compatibility.Code.Should().Be(OgcApiFeaturesImportCompatibilityCodes.NonJsonItemsEncoding);
        resource.Compatibility.ManualSteps.Should().Contain(step => step.Contains("GeoJSON", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_WithProbedPaginationButNoItemsLink_TreatsItemsEndpointAsSupported()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Demo OGC API Features",
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "buildings",
                    Links =
                    [
                        Link("queryables", "https://demo.example/ogcapi/collections/buildings/queryables", "application/schema+json"),
                        Link("describedby", "https://demo.example/ogcapi/collections/buildings/schema", "application/schema+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "https://demo.example/ogcapi/collections/buildings/items?offset=100&limit=100", "application/geo+json")
                    ],
                    CrsDeclarations = [Crs("storage", "http://www.opengis.net/def/crs/EPSG/0/4326")]
                }
            ]
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Capabilities.Should().Contain("ogcapi-features:items");
        resource.Capabilities.Should().Contain("ogcapi-features:geojson-items");
        resource.Compatibility.Level.Should().Be("compatible");
        resource.Compatibility.Code.Should().Be(OgcApiFeaturesImportCompatibilityCodes.CollectionSource);
        resource.Compatibility.Code.Should().NotBe(OgcApiFeaturesImportCompatibilityCodes.MissingItemsEndpoint);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_WithDuplicateCollectionLinks_EmitsUniqueDependencyIds()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Demo OGC API Features",
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "roads",
                    Links =
                    [
                        Link("items", "https://demo.example/ogcapi/collections/roads/items", "application/geo+json"),
                        Link("items", "https://demo.example/ogcapi/collections/roads/items", "text/html"),
                        Link("queryables", "https://demo.example/ogcapi/collections/roads/queryables", "application/schema+json"),
                        Link("describedby", "https://demo.example/ogcapi/collections/roads/schema", "application/schema+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "https://demo.example/ogcapi/collections/roads/items?offset=100&limit=100", "application/geo+json"),
                        Link("prev", "https://demo.example/ogcapi/collections/roads/items?offset=0&limit=100", "application/geo+json")
                    ],
                    CrsDeclarations = [Crs("storage", "http://www.opengis.net/def/crs/EPSG/0/4326")],
                    ItemEncodings = ["application/geo+json"]
                }
            ]
        });

        var dependencyIds = artifact.ExternalDependencies.Select(static dependency => dependency.Id).ToArray();
        dependencyIds.Should().OnlyHaveUniqueItems();

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var collectionDependencies = artifact.ExternalDependencies
            .Where(dependency => dependency.ResourceId == resource.Id)
            .ToArray();

        collectionDependencies.Should().ContainSingle(dependency => dependency.DependencyType == "items");
        collectionDependencies.Should().ContainSingle(dependency => dependency.DependencyType == "pagination");
        resource.ExternalDependencyIds.Should().BeEquivalentTo(collectionDependencies.Select(static dependency => dependency.Id));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildInventory_WithTransactionsVendorExtensionsAndMissingLinks_ReturnsManualReviewWarnings()
    {
        var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Vendor OGC API Features",
            VendorExtensions = ["x-service-cache"],
            ConformanceClasses =
            [
                "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/create-replace-delete",
                "https://vendor.example/spec/custom-ogcapi/1.0/conf/link-templates"
            ],
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "assets",
                    Links =
                    [
                        Link("items", "https://demo.example/ogcapi/collections/assets/items", "application/geo+json"),
                        Link("https://vendor.example/rel/tilejson", "https://demo.example/tiles/assets/tilejson.json", "application/json")
                    ],
                    CrsDeclarations = [Crs("storage", "https://vendor.example/crs/local-grid")],
                    ItemEncodings = ["application/geo+json", "application/vnd.flatgeobuf"],
                    VendorExtensions = ["x-symbol-library"]
                }
            ]
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Compatibility.Level.Should().Be("partial");
        resource.Compatibility.Code.Should().Be(OgcApiFeaturesImportCompatibilityCodes.ManualReview);
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("queryables", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("schema", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("pagination", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("CRS", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("link relations", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("vendor extensions", StringComparison.Ordinal));
        resource.Compatibility.Warnings.Should().Contain(warning => warning.Contains("transaction", StringComparison.OrdinalIgnoreCase));
        artifact.ScanCompleteness.MissingArtifacts.Should().BeEquivalentTo(
            "pagination:assets",
            "queryables:assets",
            "schema:assets");
        artifact.ExternalDependencies.Should().Contain(dependency =>
            dependency.DependencyType == "transactions" &&
            dependency.Compatibility.Code == OgcApiFeaturesImportCompatibilityCodes.TransactionsManualReview);
        artifact.ExternalDependencies.Should().Contain(dependency =>
            dependency.DependencyType == "vendor-extension" &&
            dependency.Compatibility.Code == OgcApiFeaturesImportCompatibilityCodes.VendorExtensionManualReview);
        artifact.ExternalDependencies.Should().Contain(dependency =>
            dependency.DependencyType == "manual-review-link" &&
            dependency.Compatibility.Code == OgcApiFeaturesImportCompatibilityCodes.ManualReview);
        artifact.FidelityClassifications.Should().Contain(record =>
            record.Category == "vendor-extension" &&
            record.AutomationStatus == MigrationFidelityAutomationStatuses.ManualReview);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("https://demo.example/ogcapi/")]
    [InlineData("")]
    public async Task ScanSourceAsync_WithFixtureSource_CapturesCollectionsSchemaPagingAndItems(string landingLinkPrefix)
    {
        using var handler = new FixtureOgcApiFeaturesHandler(landingLinkPrefix);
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

        artifact.SourceKind.Should().Be("ogc-api-features");
        artifact.AuthPosture.Mode.Should().Be("anonymous");
        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.OverallCompatibility.Level.Should().Be("compatible");

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Name.Should().Be("roads");
        resource.GeometryType.Should().Be("Point");
        resource.FeatureCount.Should().Be(2);
        resource.Fields.Should().Contain(field => field.Name == "name" && field.Alias == "Road name");
        resource.Fields.Should().Contain(field => field.Name == "speed" && field.FieldType == "integer");
        resource.Capabilities.Should().Contain([
            "ogcapi-features:items",
            "ogcapi-features:queryables",
            "ogcapi-features:schema",
            "ogcapi-features:pagination"]);
        resource.ExternalDependencyIds.Should().Contain(id => id.Contains("pagination", StringComparison.Ordinal));

        artifact.ExternalDependencies.Should().Contain(dependency =>
            dependency.DependencyType == "pagination" &&
            dependency.Metadata["queryParameters"] == "limit,offset");
        artifact.FidelityClassifications.Should().Contain(record =>
            record.SourceId == resource.Id &&
            record.Category == "feature-data" &&
            record.AutomationStatus == MigrationFidelityAutomationStatuses.Automated);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_PagedCollections_FollowsNextLinksAcrossPages()
    {
        var pages = new Dictionary<string, (string[] Ids, string? NextHref)>(StringComparer.Ordinal)
        {
            ["/ogcapi/collections"] = (["roads", "parcels"], "https://demo.example/ogcapi/collections?offset=2"),
            ["/ogcapi/collections?offset=2"] = (["buildings", "hydrants"], null)
        };
        using var handler = new PagedCollectionsOgcHandler(pages);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://demo.example") };
        var scanner = CreateScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            TimeoutSeconds = 5
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.Resources.Select(static r => r.Name).Should().Equal("buildings", "hydrants", "parcels", "roads");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_PagedCollectionsExceedingMaxCollections_CapsAndReportsPartialCompleteness()
    {
        var pages = new Dictionary<string, (string[] Ids, string? NextHref)>(StringComparer.Ordinal)
        {
            ["/ogcapi/collections"] = (["roads", "parcels"], "https://demo.example/ogcapi/collections?offset=2"),
            ["/ogcapi/collections?offset=2"] = (["buildings", "hydrants"], null)
        };
        using var handler = new PagedCollectionsOgcHandler(pages);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://demo.example") };
        var scanner = CreateScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            MaxCollections = 3,
            TimeoutSeconds = 5
        });

        artifact.Resources.Should().HaveCount(3);
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.Warnings.Should().Contain(w => w.Contains("(3)", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain(m => m.StartsWith("collections:truncated:", StringComparison.Ordinal));
        artifact.OverallCompatibility.Level.Should().Be("partial");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_PagedCollectionsReachingMaxCollectionsAtPageBoundary_ReportsPartialCompleteness()
    {
        var pages = new Dictionary<string, (string[] Ids, string? NextHref)>(StringComparer.Ordinal)
        {
            ["/ogcapi/collections"] = (["roads", "parcels"], "https://demo.example/ogcapi/collections?offset=2"),
            ["/ogcapi/collections?offset=2"] = (["buildings", "hydrants"], null)
        };
        using var handler = new PagedCollectionsOgcHandler(pages);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://demo.example") };
        var scanner = CreateScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            MaxCollections = 2,
            TimeoutSeconds = 5
        });

        artifact.Resources.Select(static r => r.Name).Should().Equal("parcels", "roads");
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.Warnings.Should().Contain(w => w.Contains("(2)", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain(m => m.StartsWith("collections:truncated:", StringComparison.Ordinal));
        artifact.OverallCompatibility.Level.Should().Be("partial");
        handler.RequestedPaths.Should().NotContain("/ogcapi/collections?offset=2");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_PagedCollectionsWithCycle_StopsWithoutLoopingAndReportsPartial()
    {
        var pages = new Dictionary<string, (string[] Ids, string? NextHref)>(StringComparer.Ordinal)
        {
            ["/ogcapi/collections"] = (["roads"], "https://demo.example/ogcapi/collections?offset=1"),
            ["/ogcapi/collections?offset=1"] = (["parcels"], "https://demo.example/ogcapi/collections")
        };
        using var handler = new PagedCollectionsOgcHandler(pages);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://demo.example") };
        var scanner = CreateScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            TimeoutSeconds = 5
        });

        artifact.Resources.Select(static r => r.Name).Should().Equal("parcels", "roads");
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("collections:paging-cycle");
        handler.RequestedPaths.Count(static p => p == "/ogcapi/collections").Should().Be(1);
    }

    private static OgcApiFeaturesMigrationScanner CreateScanner(HttpClient httpClient)
        => new(
            httpClient,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

    private sealed class PagedCollectionsOgcHandler(
        Dictionary<string, (string[] Ids, string? NextHref)> pages) : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            RequestedPaths.Add(path);
            var json = ResolveJson(path);
            return Task.FromResult<HttpResponseMessage>(json is null
                ? new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
                : new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
        }

        private string? ResolveJson(string path)
        {
            if (pages.TryGetValue(path, out var page))
            {
                return BuildCollectionsPageJson(page.Ids, page.NextHref);
            }

            return path switch
            {
                "/ogcapi/" => """{"title":"Paged OGC","links":[{"rel":"conformance","href":"https://demo.example/ogcapi/conformance","type":"application/json"},{"rel":"data","href":"https://demo.example/ogcapi/collections","type":"application/json"}]}""",
                "/ogcapi/conformance" => """{"conformsTo":["http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core","http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson"]}""",
                _ when path.EndsWith("/queryables", StringComparison.Ordinal) || path.EndsWith("/schema", StringComparison.Ordinal) => """{"type":"object","properties":{"name":{"type":"string"}}}""",
                _ when path.Contains("/items", StringComparison.Ordinal) => """{"type":"FeatureCollection","numberMatched":1,"links":[{"rel":"next","href":"https://demo.example/ogcapi/next","type":"application/geo+json"}],"features":[{"type":"Feature","id":"1","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"a"}}]}""",
                _ => null
            };
        }

        private static string BuildCollectionsPageJson(string[] ids, string? nextHref)
        {
            var collections = ids.Select(static id => $$"""
                {"id":"{{id}}","title":"{{id}}","storageCrs":"http://www.opengis.net/def/crs/OGC/1.3/CRS84","crs":["http://www.opengis.net/def/crs/EPSG/0/4326"],"links":[{"rel":"items","href":"https://demo.example/ogcapi/collections/{{id}}/items","type":"application/geo+json"},{"rel":"queryables","href":"https://demo.example/ogcapi/collections/{{id}}/queryables","type":"application/schema+json"},{"rel":"describedby","href":"https://demo.example/ogcapi/collections/{{id}}/schema","type":"application/schema+json"}]}
                """);
            var links = nextHref is null
                ? string.Empty
                : $$""", "links":[{"rel":"next","href":"{{nextHref}}","type":"application/json"}]""";
            return $$"""{"collections":[{{string.Join(",", collections)}}]{{links}}}""";
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_WithSameHostRedirect_FollowsRedirectAndScans()
    {
        using var httpClient = new HttpClient(new FixtureOgcApiFeaturesHandler())
        {
            BaseAddress = new Uri("https://demo.example")
        };
        var scanner = new OgcApiFeaturesMigrationScanner(
            httpClient,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/redirect",
            TimeoutSeconds = 5
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.Resources.Should().ContainSingle(resource => resource.Name == "roads");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_WithCrossHostRedirect_BlocksRedirectWithoutForwardingAuthorization()
    {
        var handler = new FixtureOgcApiFeaturesHandler();
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://demo.example")
        };
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret");
        var scanner = new OgcApiFeaturesMigrationScanner(
            httpClient,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/external-redirect",
            TimeoutSeconds = 5
        });

        artifact.ScanCompleteness.Status.Should().Be("failed");
        handler.RequestUris.Should().ContainSingle(uri => uri.Host == "demo.example");
        handler.RequestUris.Should().NotContain(uri => uri.Host == "other.example");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_ResolvesSharedCrsPointerAndSkipsPlainValueDescribedByProperties()
    {
        using var httpClient = new HttpClient(new SharedCrsAndPlainDescribedByHandler())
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

        artifact.ScanCompleteness.Status.Should().Be("complete");
        var resource = artifact.Resources.Should().ContainSingle().Subject;
        resource.Fields.Should().ContainSingle(field => field.Name == "name" && field.FieldType == "string");
        resource.SpatialReferences.Should().NotContain(sr => sr.SourceValue == "#/crs");
        resource.SpatialReferences.Should().Contain(sr =>
            sr.SourceValue != null && sr.SourceValue.Contains("CRS84", StringComparison.Ordinal));
        resource.SpatialReferences.Should().Contain(sr =>
            sr.SourceValue != null && sr.SourceValue.Contains("4326", StringComparison.Ordinal));
    }

    private sealed class SharedCrsAndPlainDescribedByHandler : HttpMessageHandler
    {
        private static readonly Dictionary<string, string> Responses = new(StringComparer.Ordinal)
        {
            ["/ogcapi/"] = """
                {"title":"Shared CRS API","links":[{"rel":"data","href":"https://demo.example/ogcapi/collections"},{"rel":"conformance","href":"https://demo.example/ogcapi/conformance"}]}
                """,
            ["/ogcapi/conformance"] = """{"conformsTo":["http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core"]}""",
            ["/ogcapi/collections"] = """
                {"crs":["http://www.opengis.net/def/crs/OGC/1.3/CRS84","http://www.opengis.net/def/crs/EPSG/0/4326"],"collections":[{"id":"parcels","title":"Parcels","crs":["#/crs"],"links":[{"rel":"queryables","href":"https://demo.example/ogcapi/collections/parcels/queryables"},{"rel":"describedby","href":"https://demo.example/ogcapi/collections/parcels/described"},{"rel":"items","href":"https://demo.example/ogcapi/collections/parcels/items","type":"application/geo+json"}]}]}
                """,
            ["/ogcapi/collections/parcels/queryables"] = """{"type":"object","properties":{"name":{"type":"string"}}}""",
            ["/ogcapi/collections/parcels/described"] = """
                {"type":"object","properties":{"version":"1.0","count":42,"name":{"type":"string","title":"Parcel Name"}}}
                """,
            ["/ogcapi/collections/parcels/items?limit=1"] = """
                {"type":"FeatureCollection","numberMatched":1,"links":[{"rel":"next","href":"https://demo.example/ogcapi/collections/parcels/items?offset=1&limit=1","type":"application/geo+json"}],"features":[{"type":"Feature","id":"p.1","geometry":{"type":"Point","coordinates":[-157.8583,21.3069]},"properties":{"name":"Parcel 1"}}]}
                """,
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var found = request.RequestUri?.PathAndQuery is { } path && Responses.TryGetValue(path, out var json) ? json : null;
            return Task.FromResult<HttpResponseMessage>(found is null
                ? new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
                : new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(found, System.Text.Encoding.UTF8, "application/json")
                });
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Translate_WithOgcApiFeaturesInventory_EmitsFeatureImportTarget()
    {
        var inventory = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = "https://demo.example/ogcapi/",
            Title = "Demo OGC API Features",
            Collections =
            [
                new OgcApiFeaturesCollectionSnapshot
                {
                    Id = "roads",
                    Links =
                    [
                        Link("items", "https://demo.example/ogcapi/collections/roads/items", "application/geo+json"),
                        Link("queryables", "https://demo.example/ogcapi/collections/roads/queryables", "application/schema+json"),
                        Link("describedby", "https://demo.example/ogcapi/collections/roads/schema", "application/schema+json")
                    ],
                    PaginationLinks =
                    [
                        Link("next", "https://demo.example/ogcapi/collections/roads/items?offset=100&limit=100", "application/geo+json")
                    ],
                    CrsDeclarations = [Crs("storage", "http://www.opengis.net/def/crs/EPSG/0/4326")],
                    ItemEncodings = ["application/geo+json"]
                }
            ]
        });

        var manifest = MigrationManifestTranslator.Translate(inventory, new MigrationManifestTranslationOptions
        {
            TargetServiceName = "Migrated OAPIF"
        });
        var evidence = MigrationParityEvidenceGenerator.Generate(inventory, manifest);

        var target = manifest.TargetResources.Should().ContainSingle().Subject;
        target.MigrationMode.Should().Be("feature-import");
        target.SourceProtocol.Should().Be("OGC API Features");
        target.Capabilities.Should().Contain("ogcapi-features:geojson-items");
        evidence.ManifestAvailable.Should().BeTrue();
        evidence.Sections.Should().Contain(section => section.Id == "fidelity")
            .Which.Items.Should().Contain(item => item.Id.Contains("target-exposure", StringComparison.Ordinal));
    }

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

    private static OgcApiFeaturesLink Link(string rel, string href, string? type = null)
        => new()
        {
            Rel = rel,
            Href = href,
            Type = type
        };

    private static OgcApiFeaturesCrsDeclaration Crs(string role, string value)
        => new()
        {
            Role = role,
            Value = value
        };

    private sealed class FixtureOgcApiFeaturesHandler(string landingLinkPrefix = "https://demo.example/ogcapi/") : HttpMessageHandler
    {
        public string LandingLinkPrefix { get; } = landingLinkPrefix;

        public List<Uri> RequestUris { get; } = [];

        // Response ownership transfers to the caller via the return value
        // (HttpClient's pipeline disposes it); nothing leaks here.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri.Should().NotBeNull();
            RequestUris.Add(request.RequestUri!);
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            var json = pathAndQuery switch
            {
                "/ogcapi/" => """
                    {
                      "title": "Fixture OGC API Features",
                      "version": "1.0.0",
                      "links": [
                        { "rel": "self", "href": "https://demo.example/ogcapi/", "type": "application/json" },
                        { "rel": "conformance", "href": "https://demo.example/ogcapi/conformance", "type": "application/json" },
                        { "rel": "data", "href": "https://demo.example/ogcapi/collections", "type": "application/json" }
                      ]
                    }
                    """,
                "/ogcapi/conformance" => """
                    {
                      "conformsTo": [
                        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
                        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
                        "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables"
                      ]
                    }
                    """,
                "/ogcapi/collections" => """
                    {
                      "collections": [
                        {
                          "id": "roads",
                          "title": "Roads",
                          "description": "Reference road centerlines",
                          "storageCrs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
                          "crs": ["http://www.opengis.net/def/crs/EPSG/0/4326"],
                          "links": [
                            { "rel": "items", "href": "https://demo.example/ogcapi/collections/roads/items", "type": "application/geo+json" },
                            { "rel": "queryables", "href": "https://demo.example/ogcapi/collections/roads/queryables", "type": "application/schema+json" },
                            { "rel": "describedby", "href": "https://demo.example/ogcapi/collections/roads/schema", "type": "application/schema+json" }
                          ]
                        }
                      ]
                    }
                    """,
                "/ogcapi/collections/roads/queryables" => """
                    {
                      "type": "object",
                      "properties": {
                        "name": { "type": "string", "title": "Road name", "nullable": false },
                        "speed": { "type": "integer" }
                      }
                    }
                    """,
                "/ogcapi/collections/roads/schema" => """
                    {
                      "type": "object",
                      "properties": {
                        "name": { "type": "string", "title": "Road name" },
                        "speed": { "type": "integer" }
                      }
                    }
                    """,
                "/ogcapi/collections/roads/items?limit=1" => """
                    {
                      "type": "FeatureCollection",
                      "numberMatched": 2,
                      "numberReturned": 1,
                      "links": [
                        { "rel": "self", "href": "https://demo.example/ogcapi/collections/roads/items?limit=1", "type": "application/geo+json" },
                        { "rel": "next", "href": "https://demo.example/ogcapi/collections/roads/items?offset=1&limit=1", "type": "application/geo+json" }
                      ],
                      "features": [
                        {
                          "type": "Feature",
                          "id": "road.1",
                          "geometry": { "type": "Point", "coordinates": [-157.8583, 21.3069] },
                          "properties": { "name": "King", "speed": 25 }
                        }
                      ]
                    }
                    """,
                _ => null
            };

            if (pathAndQuery == "/redirect")
            {
                return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("/ogcapi/", UriKind.Relative) }
                });
            }

            if (pathAndQuery == "/external-redirect")
            {
                return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://other.example/ogcapi/") }
                });
            }

            if (json != null && pathAndQuery == "/ogcapi/")
            {
                json = json.Replace("https://demo.example/ogcapi/", LandingLinkPrefix, StringComparison.Ordinal);
            }

            return Task.FromResult<HttpResponseMessage>(json == null
                ? new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
                : new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
        }
    }
}
