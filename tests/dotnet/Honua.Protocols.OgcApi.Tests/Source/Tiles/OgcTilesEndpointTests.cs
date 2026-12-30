// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed partial class OgcTilesEndpointTests : IAsyncLifetime
{
    // Run the tiles host as Pro so the time-series vector-tile gate
    // (temporal.time-series-tiles) passes for datetime-filtered tile requests.
    // The gate logic itself is covered by the dedicated licensing gate tests.
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("7777", HttpStatusCode.NotFound)]
    [InlineData("0", HttpStatusCode.OK)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles")]
    public async Task GetCollectionTilesets_WithSharedServiceIndex_UsesStorageIdOrReportsNotFound(
        string collectionId, HttpStatusCode expectedStatus)
    {
        _fixture.MutateV2Graph(graph => graph with
        {
            Publications = graph.Publications.Select(publication => publication with { LayerIndex = 7777 }).ToArray()
        });

        var response = await _fixture.Client.GetAsync($"/ogc/tiles/collections/{collectionId}/tiles");

        response.StatusCode.Should().Be(expectedStatus, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles")]
    public async Task GetLandingPage_ReturnsRequiredLinks(bool singleCollection)
    {
        if (singleCollection)
        {
            var otherLayers = _fixture.GetCurrentV2GraphSnapshot().Graph.Publications
                .Select(publication => publication.LayerIndex)
                .OfType<int>()
                .Where(layer => layer != WebAppFixture.TestLayerId)
                .Distinct()
                .ToArray();
            foreach (var layer in otherLayers)
            {
                _fixture.SetV2LayerEnabled(layer, enabled: false);
            }

            using var collectionsResponse = await _fixture.Client.GetAsync("/ogc/tiles/collections");
            collectionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var collections = JsonDocument.Parse(await collectionsResponse.Content.ReadAsStringAsync());
            collections.RootElement.GetProperty("collections").GetArrayLength().Should().Be(1);
        }

        var response = await _fixture.Client.GetAsync("/ogc/tiles");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var landingPage = await response.Content.ReadFromJsonAsync<LandingPage>();
        landingPage.Should().NotBeNull();
        landingPage!.Supports3d.Should().BeFalse();
        landingPage!.Links.Should().NotBeEmpty();

        var links = landingPage.Links.ToArray();
        links.Should().Contain(l => l.Rel == RelationTypes.Self);
        links.Should().Contain(l => l.Rel == RelationTypes.ServiceDesc);
        links.Should().Contain(l => l.Rel == RelationTypes.Conformance);

        // The dataset tilesets list must be advertised under the relation that matches the
        // tilesets it returns.
        var datasetTilesetsLink = links.Single(l => new Uri(l.Href).AbsolutePath == "/ogc/tiles/tiles");
        datasetTilesetsLink.Rel.Should().Be(RelationTypes.TilesetsMap);

        var tilesetsResponse = await _fixture.Client.GetAsync(new Uri(datasetTilesetsLink.Href).PathAndQuery);
        var tilesetsContent = await tilesetsResponse.Content.ReadAsStringAsync();
        tilesetsResponse.StatusCode.Should().Be(HttpStatusCode.OK, tilesetsContent);
        using var tilesets = JsonDocument.Parse(tilesetsContent);
        var dataTypes = tilesets.RootElement.GetProperty("tilesets").EnumerateArray()
            .Select(tileset => tileset.GetProperty("dataType").GetString())
            .ToArray();
        dataTypes.Should().NotBeEmpty();
        dataTypes.Should().OnlyContain(dataType => dataType == "map");

        var firstTileset = tilesets.RootElement.GetProperty("tilesets")[0];
        var metadataLink = firstTileset.GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == RelationTypes.Self);
        using var metadataResponse = await _fixture.Client.GetAsync(new Uri(metadataLink.GetProperty("href").GetString()!).PathAndQuery);
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var metadata = await metadataResponse.Content.ReadFromJsonAsync<TileSet>();
        metadata!.DataType.Should().Be("map");
        metadata.Links.Should().Contain(link => link.Rel == "item" && link.Type == MediaTypes.Png);

        using var vectorResponse = await _fixture.Client.GetAsync($"/ogc/tiles/collections/{WebAppFixture.TestLayerId}/tiles");
        vectorResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var vectorTilesets = await vectorResponse.Content.ReadFromJsonAsync<TileSetsList>();
        vectorTilesets!.Tilesets.Should().OnlyContain(tileset => tileset.DataType == "vector");

        using var selectedResponse = await _fixture.Client.GetAsync($"/ogc/tiles/tiles?collections={WebAppFixture.TestLayerId}");
        selectedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var selectedTilesets = await selectedResponse.Content.ReadFromJsonAsync<TileSetsList>();
        selectedTilesets!.Tilesets.Should().OnlyContain(tileset => tileset.DataType == "vector");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/conformance")]
    public async Task GetConformance_ReturnsTilesConformanceClasses()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/conformance");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var conformance = await response.Content.ReadFromJsonAsync<ConformanceDeclaration>();
        conformance.Should().NotBeNull();

        var classes = conformance!.ConformsTo.ToArray();
        classes.Should().Contain("http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/core");
        classes.Should().Contain("http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/tilesets-list");
        classes.Should().Contain("http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/tileset");
        classes.Should().Contain("http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/mvt");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/openapi.json")]
    public async Task GetOpenApi_ReturnsJson()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/openapi.json");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().StartWith("application/vnd.oai.openapi+json");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/openapi.json")]
    public async Task GetOpenApi_TileOperations_EndTheirIdsWithTheStandardSuffixes()
    {
        using var document = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/ogc/tiles/openapi.json"));

        var ids = document.RootElement.GetProperty("paths").EnumerateObject()
            .Select(path => path.Value.GetProperty("get").GetProperty("operationId").GetString()!).ToArray();
        foreach (var suffix in new[] { "getTileSetsList", "getTileSet", "getTile" })
        {
            ids.Should().ContainSingle(id => id.EndsWith($".dataset.vector.{suffix}", StringComparison.Ordinal));
            ids.Should().ContainSingle(id => id.EndsWith($".collection.vector.{suffix}", StringComparison.Ordinal));
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/openapi.json")]
    public async Task GetOpenApi_DocumentsSecuritySchemesAndProtectedResponses()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/openapi.json");

        response.Be200Ok();

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var securitySchemes = json.RootElement
            .GetProperty("components")
            .GetProperty("securitySchemes");
        securitySchemes.TryGetProperty("ApiKeyAuth", out _).Should().BeTrue();
        securitySchemes.TryGetProperty("BearerAuth", out _).Should().BeTrue();

        var collections = json.RootElement.GetProperty("paths")
            .GetProperty("/collections")
            .GetProperty("get")
            .GetProperty("responses");
        collections.TryGetProperty("401", out _).Should().BeTrue();
        collections.TryGetProperty("403", out _).Should().BeTrue();

        var datasetTile = json.RootElement.GetProperty("paths")
            .GetProperty("/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")
            .GetProperty("get");
        datasetTile.TryGetProperty("security", out var security).Should().BeTrue();
        security.ValueKind.Should().Be(JsonValueKind.Array);
        datasetTile.GetProperty("responses").TryGetProperty("401", out _).Should().BeTrue();
        datasetTile.GetProperty("responses").TryGetProperty("403", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_ReturnsCollections()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var collections = await response.Content.ReadFromJsonAsync<Collections>();
        collections.Should().NotBeNull();
        collections!.CollectionList.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_ProtocolDisabled_ReturnsNotFound()
    {
        await UpdateServiceProtocolsAsync();

        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_ReturnsCollectionMetadata()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var collection = await response.Content.ReadFromJsonAsync<CollectionInfo>();
        collection.Should().NotBeNull();
        collection!.Links.Should().Contain(l => l.Rel == RelationTypes.TilesetsVector);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_ProtocolDisabled_ReturnsNotFound()
    {
        await UpdateServiceProtocolsAsync();

        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_RetiredPublication_ReturnsNotFoundAndIsNotListed()
    {
        _fixture.SetV2LayerEnabled(WebAppFixture.TestLayerId, enabled: false);

        var collectionResponse = await _fixture.Client.GetAsync(
            $"/ogc/tiles/collections/{WebAppFixture.TestLayerId}");
        var listResponse = await _fixture.Client.GetAsync("/ogc/tiles/collections");
        var collections = await listResponse.Content.ReadFromJsonAsync<Collections>();

        collectionResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        listResponse.Be200Ok();
        collections.Should().NotBeNull();
        collections!.CollectionList.Should().NotContain(collection =>
            string.Equals(
                collection.Id,
                WebAppFixture.TestLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_WithTemporalFields_AdvertisesTemporalExtent()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0");

        response.Be200Ok();

        var collection = await response.Content.ReadFromJsonAsync<CollectionInfo>();
        collection.Should().NotBeNull();
        collection!.Extent.Should().NotBeNull();
        collection.Extent!.Temporal.Should().NotBeNull();
        collection.Extent.Temporal!.Interval.Should().NotBeEmpty();
        collection.Extent.Temporal.Interval[0].Length.Should().Be(2);
        collection.Extent.Temporal.Interval[0][0].Should().Be("2022-12-31T23:00:00Z");
        collection.Extent.Temporal.Interval[0][1].Should().Be("2024-10-15T00:00:00Z");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    public async Task GetDatasetTilesets_ReturnsTilesetsList()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();
        tilesets!.Tilesets.Should().NotBeEmpty();
        tilesets.Tilesets.First().DataType.Should().Be("map");
        tilesets.Tilesets.First().Links.Should().Contain(l => l.Rel == RelationTypes.TilingScheme);
        tilesets.Tilesets.First().Links.Should().Contain(l => l.Rel == "item" && l.Type == MediaTypes.Png);
        tilesets.Tilesets.First().Links.Should().NotContain(l => l.Rel == "item" && l.Type == MediaTypes.Mvt);
        tilesets.Tilesets.First().Links.Should().NotContain(l => l.Href.Contains("collections=", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    public async Task GetDatasetTilesets_ProtocolDisabled_ReturnsNotFound()
    {
        await UpdateServiceProtocolsAsync();

        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    public async Task GetDatasetTilesets_WithCollections_KeepsTheirOrderInLinks()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles?collections=1,0");

        response.Be200Ok();

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();
        tilesets!.Tilesets.Should().NotBeEmpty();
        tilesets.Tilesets.First().DataType.Should().Be("map");
        tilesets.Tilesets.SelectMany(tileset => tileset.Links).Should().Contain(
            link => link.Href.Contains("collections=1,0", StringComparison.OrdinalIgnoreCase) &&
                    link.Href.Contains("f=png", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    public async Task GetDatasetTileset_ReturnsTilesetMetadata()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad?collections=0");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.DataType.Should().Be("vector");
        tileset!.Links.Should().Contain(l => l.Rel == RelationTypes.TilingScheme);
        tileset.Links.Should().Contain(l => l.Rel == "item" && l.Type == MediaTypes.Mvt);
        tileset.Links.Should().NotContain(l => l.Rel == "item" && l.Type == MediaTypes.Png);
        tileset.MediaTypes.Should().NotBeNull();
        tileset.MediaTypes!.Value.Should().Contain(MediaTypes.Mvt);
        tileset.MediaTypes!.Value.Should().Contain(MediaTypes.Png);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    public async Task GetDatasetTileset_WithMalformedCollectionsDelimiter_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad?collections=0,");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    public async Task GetDatasetTileset_WithoutCollections_WhenMultipleCollectionsExist_ReturnsTilesetMetadata()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.DataType.Should().Be("map");
        tileset!.Links.Should().Contain(l => l.Rel == RelationTypes.TilingScheme);
        tileset.Links.Should().Contain(l => l.Rel == "item" && l.Type == MediaTypes.Png);
        tileset.Links.Should().NotContain(l => l.Rel == "item" && l.Type == MediaTypes.Mvt);
        tileset.MediaTypes.Should().NotBeNull();
        tileset.MediaTypes!.Value.Should().Equal(MediaTypes.Png);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTileset_WithMoreCollectionsThanPngCap_AdvertisesTemplateThatResolves()
    {
        AddCollectionClones(count: 17);

        using var collectionsResponse = await _fixture.Client.GetAsync("/ogc/tiles/collections");
        using var collections = JsonDocument.Parse(await collectionsResponse.Content.ReadAsStringAsync());
        collections.RootElement.GetProperty("collections").GetArrayLength().Should().BeGreaterThan(16);

        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad");
        response.Be200Ok();
        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset!.Description.Should().Contain("first 16");
        tileset.Links.Should().Contain(link => link.Rel == RelationTypes.Self && !link.Href.Contains("collections=", StringComparison.Ordinal));
        var template = tileset.Links.Single(link => link.Rel == "item" && link.Type == MediaTypes.Png).Href;
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(template.Replace("{tileMatrix}/{tileRow}/{tileCol}", "0/0/0", StringComparison.Ordinal)).Query);
        query["collections"]!.Split(',').Should().HaveCount(16);

        var listResponse = await _fixture.Client.GetAsync("/ogc/tiles/tiles");
        listResponse.Be200Ok();
        var list = await listResponse.Content.ReadFromJsonAsync<TileSetsList>();
        list!.Tilesets.First().Links.Single(link => link.Rel == "item" && link.Type == MediaTypes.Png).Href.Should().Be(template);

        var tile = await _fixture.Client.GetAsync(new Uri(template.Replace("{tileMatrix}/{tileRow}/{tileCol}", "0/0/0", StringComparison.Ordinal)).PathAndQuery);
        tile.StatusCode.Should().Be(HttpStatusCode.OK);
        tile.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
    }

    private void AddCollectionClones(int count)
    {
        _fixture.MutateV2Graph(graph =>
        {
            var publication = graph.Publications.First(candidate => candidate.LayerIndex == WebAppFixture.TestLayerId);
            var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ResourceId);
            var sourceBindings = graph.StorageBindings
                .Where(binding => string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
                .ToArray();
            var clones = Enumerable.Range(1, count)
                .Select(i => CloneCollectionEntry(9000 + i, (resource, publication, sourceBindings)))
                .ToArray();
            return graph with
            {
                Resources = graph.Resources.Concat(clones.Select(clone => clone.Resource)).ToArray(),
                StorageBindings = graph.StorageBindings.Concat(clones.SelectMany(clone => clone.Bindings)).ToArray(),
                Publications = graph.Publications.Concat(clones.Select(clone => clone.Publication)).ToArray(),
            };
        });
    }

    private static (MetadataV2Object Resource, MetadataV2StorageBinding[] Bindings, MetadataV2Layer Publication) CloneCollectionEntry(
        int index,
        (MetadataV2Object Resource, MetadataV2Layer Publication, MetadataV2StorageBinding[] SourceBindings) template)
    {
        var id = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (resource, publication, sourceBindings) = template;
        var clonedResourceId = $"{resource.Metadata.Id}-cap-{id}";
        var clonedBindings = sourceBindings.Select(binding => binding with
        {
            Metadata = binding.Metadata with { Id = $"{binding.Metadata.Id}-cap-{id}" },
            ResourceId = clonedResourceId,
        }).ToArray();
        var bindingIdMap = sourceBindings
            .Zip(clonedBindings, static (original, cloned) => (original.Metadata.Id, ClonedId: cloned.Metadata.Id))
            .ToDictionary(static pair => pair.Id, static pair => pair.ClonedId, StringComparer.Ordinal);
        string? MapBindingId(string? bindingId)
            => bindingId is not null && bindingIdMap.TryGetValue(bindingId, out var mapped) ? mapped : bindingId;

        return (
            Resource: resource with
            {
                Metadata = resource.Metadata with { Id = clonedResourceId, Name = $"{resource.Metadata.Name}_cap_{id}" },
                PrimaryStorageBindingId = MapBindingId(resource.PrimaryStorageBindingId),
                StorageBindingIds = resource.StorageBindingIds.Select(bindingId => MapBindingId(bindingId)!).ToArray(),
            },
            Bindings: clonedBindings,
            Publication: publication with
            {
                Metadata = publication.Metadata with { Id = $"{publication.Metadata.Id}-cap-{id}" },
                ResourceId = clonedResourceId,
                StorageBindingId = MapBindingId(publication.StorageBindingId),
                Identifier = publication.Identifier with { Value = id },
                LayerIndex = index,
                ServiceLocalId = $"cap-{id}",
                IsPrimary = true,
            });
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    public async Task GetDatasetTileset_WithMultipleCollections_KeepsTheirOrderInLinksAndUsesDatasetMetadataLink()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad?collections=1,0");

        response.Be200Ok();

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.DataType.Should().Be("map");
        tileset.Links.Should().Contain(
            link => link.Rel == "item" &&
                    link.Type == MediaTypes.Png &&
                    link.Href.Contains("collections=1,0", StringComparison.OrdinalIgnoreCase) &&
                    link.Href.Contains("f=png", StringComparison.OrdinalIgnoreCase));
        tileset.Links.Should().NotContain(link => link.Rel == "item" && link.Type == MediaTypes.Mvt);
        tileset.Links.Should().Contain(link => link.Rel == RelationTypes.Geodata && link.Href.EndsWith("/ogc/features/collections", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles")]
    public async Task GetCollectionTilesets_ReturnsTilesetsList()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0/tiles");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();
        tilesets!.Tilesets.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}")]
    public async Task GetCollectionTileset_ReturnsTilesetMetadata()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0/tiles/WebMercatorQuad");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.Links.Should().Contain(l => l.Rel == RelationTypes.TilingScheme);
        tileset.Links.Should().Contain(l => l.Rel == "item");

        var tileLimits = _fixture.Services.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        var minZoom = Math.Max(0, tileLimits.MinTileZoom);
        var maxZoom = Math.Max(minZoom, tileLimits.MaxTileZoom);
        tileset.TileMatrixSetLimits.Should().NotBeNull();
        tileset.TileMatrixSetLimits!.Value.Should().HaveCount(maxZoom - minZoom + 1);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_ReturnsMvtOrNoContent()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WithUnsupportedCrs_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?crs=EPSG:4326");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithUnknownSubsetAxis_ReturnsBadRequest()
    {
        // CITE guard: the vertical-subset support for elevation must
        // NOT accept an unknown / non-vertical axis. The easting axis E(...) must still 400 —
        // this is the assertion behind CITE API Tiles 16/16 "unknown subset is rejected".
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?subset=E(0:1)");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithVerticalSubsetValue_IsAccepted()
    {
        // A vertical (Z) subset is accepted and RECORDED (not rendered).
        // The request must not 400; it returns a tile or NoContent like an ordinary
        // tile request. The vertical selection is record-but-don't-render for vector layers
        // (documented divergence in TilesEndpoints.cs).
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?subset=" + Uri.EscapeDataString("Z(100)"));
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithVerticalSubsetInterval_IsAccepted()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?subset=" + Uri.EscapeDataString("elevation(100:300)"));
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithMalformedVerticalSubset_ReturnsBadRequest()
    {
        // A recognized vertical axis with a non-numeric value is malformed and must 400.
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?subset=" + Uri.EscapeDataString("Z(abc)"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithVerticalSubsetInvertedInterval_ReturnsBadRequest()
    {
        // Out-of-range / inverted vertical interval is malformed and must 400.
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?subset=" + Uri.EscapeDataString("Z(300:100)"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow:int}/{tileCol:int}")]
    public async Task GetTile_WithDatetime_ReturnsMvtOrNoContent()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?datetime=2023-01-02T00:00:00Z");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTile_ReturnsMvtOrNoContent()
    {
        var response = await GetDatasetTileAsync("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0", MediaTypes.Mvt);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTile_WithoutCollections_WhenMultipleCollectionsExist_ReturnsBadRequest()
    {
        var response = await GetDatasetTileAsync("/ogc/tiles/tiles/WebMercatorQuad/0/0/0", MediaTypes.Mvt);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTile_WithMultipleCollections_ReturnsBadRequest()
    {
        var response = await GetDatasetTileAsync("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=1,0", MediaTypes.Mvt);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTile_WithoutFormatOrAccept_ReturnsPngMapTile()
    {
        // The dataset tileset is a map tileset advertising only image/png.
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetDatasetTile_WithNoAcceptableTileFormat_ReturnsNotAcceptable()
    {
        var response = await GetDatasetTileAsync("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0", "application/json");

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    private async Task<HttpResponseMessage> GetDatasetTileAsync(string url, string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd(accept);
        return await _fixture.Client.SendAsync(request);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets")]
    public async Task GetTileMatrixSets_ReturnsWebMercatorQuad()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var list = await response.Content.ReadFromJsonAsync<TileMatrixSetsList>();
        list.Should().NotBeNull();
        list!.TileMatrixSets.Should().Contain(item => item.Id == "WebMercatorQuad");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets/{tileMatrixSetId}")]
    public async Task GetTileMatrixSet_ReturnsDefinition()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets/WebMercatorQuad");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var definition = await response.Content.ReadFromJsonAsync<TileMatrixSetDefinition>();
        definition.Should().NotBeNull();
        definition!.TileMatrices.Should().NotBeEmpty();
    }

    private Task UpdateServiceProtocolsAsync()
    {
        // Protocol gating reads MetadataV2Service.Protocols.
        // Seed the in-memory test graph directly via the fixture helper.
        _fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            enabledProtocols: ServiceProtocols.All
                .Where(protocol => !string.Equals(protocol, ServiceProtocols.OgcApiTiles, StringComparison.Ordinal))
                .ToArray());
        return Task.CompletedTask;
    }
}
