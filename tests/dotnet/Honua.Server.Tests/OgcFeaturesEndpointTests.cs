// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using FluentAssertions;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.OgcApiFeatures)]
[Collection("Database.CoreEndpoints")]
public sealed class OgcFeaturesEndpointTests(OgcFeaturesEndpointTests.FeaturesHost host)
    : IClassFixture<OgcFeaturesEndpointTests.FeaturesHost>
{
    private readonly WebAppFixture _fixture = host.Fixture;

    // One host per class for the cases that only read. Cases that retire a layer or rewrite catalog
    // rows run on a dedicated host (WithDedicatedHostAsync) so later cases still see the seeded catalog.
    public sealed class FeaturesHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = CreateFixture();

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    private static WebAppFixture CreateFixture()
        => new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    private static async Task WithDedicatedHostAsync(Func<WebAppFixture, Task> testBody)
    {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try
        {
            await testBody(fixture);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features")]
    public async Task GetLandingPage_ReturnsValidLandingPageWithRequiredLinks()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features");

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var landingPage = await response.Content.ReadFromJsonAsync<LandingPage>();
        landingPage.Should().NotBeNull();
        landingPage!.Title.Should().NotBeNullOrEmpty();
        landingPage.Description.Should().NotBeNullOrEmpty();
        landingPage.Supports3d.Should().BeFalse();
        landingPage.Links.Should().NotBeEmpty();

        // Verify required links exist
        var links = landingPage.Links.ToArray();
        links.Should().Contain(l => l.Rel == RelationTypes.Self);
        links.Should().Contain(l => l.Rel == RelationTypes.ServiceDesc);
        links.Should().Contain(l => l.Rel == RelationTypes.Conformance);
        links.Should().Contain(l => l.Rel == RelationTypes.Data);
        links.Should().NotContain(l => l.Rel == RelationTypes.ServiceDoc && l.Href.EndsWith("/api-docs", StringComparison.Ordinal));

        // Verify link structure
        links.Where(l => !string.IsNullOrEmpty(l.Href)).Should().HaveCount(links.Length);
        links.Where(l => !string.IsNullOrEmpty(l.Type)).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task GetConformance_ReturnsValidConformanceDeclarationWithRequiredClasses()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features/conformance");

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var conformance = await response.Content.ReadFromJsonAsync<ConformanceDeclaration>();
        conformance.Should().NotBeNull();
        conformance!.ConformsTo.Should().NotBeEmpty();

        var conformanceClasses = conformance.ConformsTo.ToArray();

        // Verify required OGC API Features Core conformance classes
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core");
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30");
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/html");
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson");

        // Verify OGC API Common conformance classes
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/core");
        conformanceClasses.Should().Contain("http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/landing-page");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features")]
    public async Task GetLandingPage_IncludesCorrectBaseUrl()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features");

        // Assert
        response.Be200Ok();

        var landingPage = await response.Content.ReadFromJsonAsync<LandingPage>();
        landingPage.Should().NotBeNull();

        // Verify that links use the correct base URL
        var links = landingPage!.Links.ToArray();
        var selfLink = links.First(l => l.Rel == RelationTypes.Self);
        selfLink.Href.Should().EndWith("/ogc/features");
        selfLink.Href.Should().StartWith("http");

        var conformanceLink = links.First(l => l.Rel == RelationTypes.Conformance);
        conformanceLink.Href.Should().EndWith("/ogc/features/conformance");
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("GET /ogc/features")]
    public async Task GetLandingPage_ReturnsCacheHeaders()
    {
        var client = _fixture.CreateClient();

        var response = await client.GetAsync("/ogc/features");

        response.Be200Ok();
        response.Headers.Should().ContainKey("Cache-Control");
        response.Headers.CacheControl?.Public.Should().BeTrue();
        response.Headers.CacheControl?.NoStore.Should().BeFalse();
        response.Headers.CacheControl?.MaxAge.Should().BeGreaterThan(TimeSpan.Zero);
        response.Headers.CacheControl?.SharedMaxAge.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task GetConformance_ReturnsCacheHeaders()
    {
        var client = _fixture.CreateClient();

        var response = await client.GetAsync("/ogc/features/conformance");

        response.Be200Ok();
        response.Headers.Should().ContainKey("Cache-Control");
        response.Headers.CacheControl?.Public.Should().BeTrue();
        response.Headers.CacheControl?.NoStore.Should().BeFalse();
        response.Headers.CacheControl?.MaxAge.Should().BeGreaterThan(TimeSpan.Zero);
        response.Headers.CacheControl?.SharedMaxAge.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [IntegrationTheory]
    [InlineData("/ogc/features")]
    [InlineData("/ogc/features/conformance")]
    [Operation(Operations.Cache)]
    [Endpoint("GET /ogc/features")]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task GetMetadata_WithCredentials_DoesNotPermitStorage(string path)
    {
        using var client = _fixture.CreateAdminClient();

        var response = await client.GetAsync(path);

        response.Be200Ok();
        response.Headers.CacheControl!.Private.Should().BeTrue();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Headers.CacheControl.Public.Should().BeFalse();
        response.Headers.CacheControl.MaxAge.Should().BeNull();
        response.Headers.CacheControl.SharedMaxAge.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections")]
    public async Task GetCollections_ReturnsValidCollectionsWithLayers()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features/collections");

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var collections = await response.Content.ReadFromJsonAsync<Collections>();
        collections.Should().NotBeNull();
        collections!.CollectionList.Should().NotBeEmpty();
        collections.Links.Should().NotBeEmpty();

        // Verify required links exist
        var links = collections.Links.ToArray();
        links.Should().Contain(l => l.Rel == RelationTypes.Self);
        links.Should().Contain(l => l.Rel == "parent");

        // Verify collections have required properties
        var firstCollection = collections.CollectionList.First();
        firstCollection.Id.Should().NotBeNullOrEmpty();
        firstCollection.Links.Should().NotBeEmpty();
        firstCollection.ItemType.Should().Be("feature");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections")]
    public Task GetCollections_RetiredPublication_IsNotListedOrDirectlyAddressable()
        => WithDedicatedHostAsync(async fixture =>
        {
            fixture.SetV2LayerEnabled(WebAppFixture.TestLayerId, enabled: false);

            var listResponse = await fixture.Client.GetAsync("/ogc/features/collections");
            var directResponse = await fixture.Client.GetAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}");
            var collections = await listResponse.Content.ReadFromJsonAsync<Collections>();

            listResponse.Be200Ok();
            collections.Should().NotBeNull();
            collections!.CollectionList.Should().NotContain(collection =>
                string.Equals(
                    collection.Id,
                    WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase));
            directResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        });

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections")]
    public Task GetCollections_UsesServiceAccessPolicyWhenLayerPolicyIsMissing()
        => WithDedicatedHostAsync(async fixture =>
        {
            var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
            // Route the literal honua.layers/honua.services UPDATE through the shared
            // schema-mutation advisory lock so it serializes with parallel-collection seeders
            // instead of racing the catalog and deadlocking (40P01).
            await fixture.Postgres.ApplyGlobalSeedSqlAsync(
                """
                UPDATE honua.layers
                SET metadata = NULL
                WHERE layer_id = @layerId;

                UPDATE honua.services
                SET metadata = jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
                WHERE service_name IN (
                    SELECT service_name
                    FROM honua.service_layers
                    WHERE layer_id = @layerId
                );
                """,
                command => command.Parameters.AddWithValue("@layerId", WebAppFixture.TestLayerId),
                schema);

            var response = await fixture.Client.GetAsync("/ogc/features/collections");

            response.Be200Ok();

            var collections = await response.Content.ReadFromJsonAsync<Collections>();
            collections.Should().NotBeNull();
            collections!.CollectionList.Select(collection => collection.Id)
                .Should()
                .Contain(WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture));
        });

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task GetCollection_WithValidId_ReturnsCollectionMetadata()
    {
        // Arrange
        var client = _fixture.CreateClient();
        var collectionId = "0"; // Layer ID from TestLayerCatalog

        // Act
        var response = await client.GetAsync($"/ogc/features/collections/{collectionId}");

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var collection = await response.Content.ReadFromJsonAsync<CollectionInfo>();
        collection.Should().NotBeNull();
        collection!.Id.Should().Be(collectionId);
        collection.Links.Should().NotBeEmpty();
        collection.ItemType.Should().Be("feature");

        // Verify required links exist
        var links = collection.Links.ToArray();
        links.Should().Contain(l => l.Rel == RelationTypes.Self);
        links.Should().Contain(l => l.Rel == RelationTypes.Data); // Items link
        links.Should().Contain(l => l.Rel == "parent");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task GetCollection_WithInvalidId_Returns404()
    {
        // Arrange
        var client = _fixture.CreateClient();
        var invalidCollectionId = "nonexistent_layer";

        // Act
        var response = await client.GetAsync($"/ogc/features/collections/{invalidCollectionId}");

        // Assert
        response.HaveStatusCode(System.Net.HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections")]
    public async Task GetCollections_IncludesCorrectBaseUrl()
    {
        // Arrange
        var client = _fixture.CreateClient();

        // Act
        var response = await client.GetAsync("/ogc/features/collections");

        // Assert
        response.Be200Ok();

        var collections = await response.Content.ReadFromJsonAsync<Collections>();
        collections.Should().NotBeNull();

        // Verify that links use the correct base URL
        var links = collections!.Links.ToArray();
        var selfLink = links.First(l => l.Rel == RelationTypes.Self);
        selfLink.Href.Should().EndWith("/ogc/features/collections");
        selfLink.Href.Should().StartWith("http");

        // Verify collection links are correct
        if (collections.CollectionList.Length > 0)
        {
            var firstCollection = collections.CollectionList.First();
            var collectionSelfLink = firstCollection.Links.First(l => l.Rel == RelationTypes.Self);
            collectionSelfLink.Href.Should().Contain($"/ogc/features/collections/{firstCollection.Id}");
        }
    }
}
