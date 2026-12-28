// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Infrastructure;

[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
public sealed class EmptyServerCatalogEndpointTests(EmptyServerCatalogEndpointTests.EmptyCatalogHost host)
    : IClassFixture<EmptyServerCatalogEndpointTests.EmptyCatalogHost>
{
    private readonly WebAppFixture _fixture = host.Fixture;

    // One host for the class: every case reads the same empty catalog.
    public sealed class EmptyCatalogHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = CreateEmptyCatalogFixture();

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    private static WebAppFixture CreateEmptyCatalogFixture()
    {
        // Provide an in-memory graph with zero services/resources/publications to
        // simulate a freshly deployed server that has never had a dataset published.
        var emptyGraph = new TestMetadataV2GraphBuilder().Build();

        return new WebAppFixture()
            // A fresh instance seeds a default layerless "geoprocessing" GPServer service so
            // the GP facade is drivable out of the box (enabled by default
            // via GeoprocessingSeedHostedService -> GeoprocessingServiceSeeder). That seed
            // writes a service into the (otherwise empty) graph store at startup, so this
            // "genuinely empty server" scenario would advertise one GPServer entry and the
            // zero-services assertion below would fail. Turn the seed off — matching the CITE
            // conformance compose files (HONUA_GEOPROCESSING_SEED_DEFAULT_SERVICE=false) — so
            // the graph stays empty and the empty-graph path (200, not 500)
            // is exercised on a truly clean catalog.
            .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["HONUA_GEOPROCESSING_SEED_DEFAULT_SERVICE"] = "false",
                    // The default public locator is independent of graph publications.
                    ["Geocoding:Enabled"] = "false",
                })))
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.RemoveAll<IMetadataV2GraphStore>();
                var provider = new TestMetadataV2GraphProvider(emptyGraph);
                services.AddSingleton(provider);
                services.AddSingleton<IMetadataV2GraphProvider>(provider);
                services.AddSingleton<IMetadataV2GraphStore>(provider);

                // GET /rest/services composes its directory from the metadata graph PLUS the
                // scene registry (GeoservicesCatalogEndpoints.AppendSceneServerEntriesAsync ->
                // ISceneRegistrationService), which is DB-backed and independent of the graph.
                // Emptying only the graph left the registry reading shared state, so a scene
                // registered elsewhere in a merge-train batch made this "empty" server advertise
                // one service and the zero-services assertion flaked. Pin an empty scene registry
                // so the catalog is deterministically empty regardless of edition or batch state.
                services.RemoveAll<ISceneRegistrationService>();
                services.AddSingleton<ISceneRegistrationService>(new StubRegistrationService());
            });
    }

    // --- STAC ---

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetStacCatalog_FreshServer_Returns200WithEmptyChildLinks()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/stac");

        // Assert — must be 200, not 500
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a fresh server with no datasets must return a valid empty STAC catalog, not 500");

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // Valid STAC catalog structure
        root.GetProperty("type").GetString().Should().Be("Catalog");
        root.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        root.GetProperty("description").GetString().Should().NotBeNullOrEmpty();

        // Links array must exist and contain the mandatory self/root/conformance links
        root.GetProperty("links").GetArrayLength().Should().BeGreaterThan(0,
            "even an empty STAC catalog must have self, root, conformance, and search links");

        // No child collection links — zero datasets
        var links = root.GetProperty("links").EnumerateArray().ToArray();
        var childLinks = links.Where(l =>
        {
            if (!l.TryGetProperty("rel", out var rel))
            {
                return false;
            }

            return rel.GetString() == "child";
        }).ToArray();
        childLinks.Should().BeEmpty("an empty server should not advertise any child collection links");
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetStacCatalog_FreshServer_ReturnsValidContentType()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/stac");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json",
            "STAC catalog must be returned as JSON");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("type").GetString().Should().Be("Catalog");
        root.GetProperty("links").EnumerateArray()
            .Should().Contain(l => l.GetProperty("rel").GetString() == "self")
            .And.NotContain(l => l.GetProperty("rel").GetString() == "child");
    }

    // --- GSR site root ---

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /")]
    [Endpoint("GET /rest")]
    [Endpoint("GET /arcgis")]
    public async Task SiteRoot_RedirectsToTheServicesDirectory()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        foreach (var path in new[] { "/", "/rest", "/arcgis" })
        {
            using var get = await client.GetAsync(path);
            AssertRedirectsToServicesDirectory(get, path);

            using var headRequest = new HttpRequestMessage(HttpMethod.Head, path);
            using var head = await client.SendAsync(headRequest);
            AssertRedirectsToServicesDirectory(head, path);
        }

        using var following = _fixture.CreateClient(allowAutoRedirect: true);
        using var followed = await following.GetAsync("/");
        followed.StatusCode.Should().Be(HttpStatusCode.OK);
        followed.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
    }

    private static void AssertRedirectsToServicesDirectory(HttpResponseMessage response, string path)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, $"{path} is an ArcGIS site-root probe and must not 404");
        response.Headers.Location.Should().NotBeNull();
        var location = response.Headers.Location!;
        var locationPath = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        locationPath.Should().Be("/rest/services");
    }

    // --- GeoServices /rest/services ---

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services")]
    public async Task GetRestServices_FreshServer_Returns200WithEmptyServicesList()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/rest/services");

        // Assert — must be 200, not 500
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a fresh server with no datasets must return a valid empty services directory, not 500");

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // Valid GeoServices directory structure.
        // Honua does not advertise the reference GSR server version (see NoGeoServicesServerVersionTests).
        // A fresh server still publishes the built-in Utilities/PrintingTools GPServer.
        root.TryGetProperty("currentVersion", out _).Should().BeFalse();
        var services = root.GetProperty("services").EnumerateArray().ToArray();
        services.Should().ContainSingle();
        services[0].GetProperty("name").GetString().Should().Be("Utilities/PrintingTools");
        services[0].GetProperty("type").GetString().Should().Be("GPServer");
        root.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString())
            .Should().Equal("Utilities");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services")]
    public async Task GetRestServices_FreshServer_ReturnsValidJson()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/rest/services");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json",
            "GeoServices directory must be returned as JSON");

        var content = await response.Content.ReadAsStringAsync();
        var act = () => JsonDocument.Parse(content);
        act.Should().NotThrow("response body must be valid JSON");
    }

    // --- OGC API Features landing page ---

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/features")]
    public async Task GetOgcFeaturesLandingPage_FreshServer_Returns200WithValidLinks()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features");

        // Assert — must be 200, not 500
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a fresh server with no datasets must return a valid OGC API landing page, not 500");

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // OGC API - Features Core requires title/description/links on the landing page.
        root.GetProperty("links").GetArrayLength().Should().BeGreaterThan(0,
            "the landing page must always carry self/conformance/collections links");
    }

    // --- OGC API Features collections ---

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/features/collections")]
    public async Task GetOgcFeaturesCollections_FreshServer_Returns200WithEmptyCollections()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features/collections");

        // Assert — must be 200, not 500
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a fresh server with no datasets must return a valid empty collections document, not 500");

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("collections").GetArrayLength().Should().Be(0,
            "an empty server should advertise zero collections");
        root.GetProperty("links").GetArrayLength().Should().BeGreaterThan(0,
            "even an empty collections document must carry a self link");
    }

    // --- OData service document ---

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /odata")]
    public async Task GetODataServiceDocument_FreshServer_Returns404NotFiveHundred()
    {
        // The OData service document's documented empty-state contract is a 404 OData
        // error ("OData is not enabled for any available service") — see
        // ODataMetadataHandler.HandleGetServiceDocument and the endpoint's Produces(404).
        // A fresh server must reach that contract: resolving
        // publications threw and the endpoint returned 500. Pin the deliberate 404 here.

        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/odata");

        // Assert — must be the documented 404 OData error, never 500
        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a fresh server with no datasets must surface OData's documented not-enabled error, not 500");

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString()
            .Should().Be("ResourceNotFound", "the body must be a valid OData v4 error document");
    }
}
