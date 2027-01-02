// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed class OgcTilesCrsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    public async Task GetTilesets_IncludesBothTileMatrixSets()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();
        tilesets!.Tilesets.Should().NotBeEmpty();

        var tmsIds = tilesets.Tilesets.Select(t => t.TileMatrixSetId).Distinct().ToArray();
        tmsIds.Should().Contain("WebMercatorQuad");
        tmsIds.Should().Contain("WorldCRS84Quad");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WorldCRS84Quad_ReturnsTile()
    {
        // The dataset tileset defaults to PNG without f/Accept; ask for MVT explicitly.
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/ogc/tiles/tiles/WorldCRS84Quad/0/0/0?collections=0");
        request.Headers.Accept.ParseAdd(MediaTypes.Mvt);
        var response = await _fixture.Client.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WorldCRS84Quad_UsesGeographicTileEnvelopeForMvt()
    {
        await InsertPointAsync(lon: -45.0, lat: 45.0, "CRS84-only MVT point");

        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WorldCRS84Quad/1/0/1?f=mvt");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the feature is inside CRS84 z=1 row=0 col=1 but outside the WebMercator tile with the same x/y/z");
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        content.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets")]
    public async Task GetTileMatrixSets_IncludesBothSets()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var list = await response.Content.ReadFromJsonAsync<TileMatrixSetsList>();
        list.Should().NotBeNull();
        list!.TileMatrixSets.Should().Contain(item => item.Id == "WebMercatorQuad");
        list.TileMatrixSets.Should().Contain(item => item.Id == "WorldCRS84Quad");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets/{tileMatrixSetId}")]
    public async Task GetTileMatrixSet_WorldCRS84Quad_ReturnsDefinition()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets/WorldCRS84Quad");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var definition = await response.Content.ReadFromJsonAsync<TileMatrixSetDefinition>();
        definition.Should().NotBeNull();
        definition!.Id.Should().Be("WorldCRS84Quad");
        definition.Crs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
        definition.TileMatrices.Should().NotBeEmpty();

        // At zoom 0, WorldCRS84Quad has 2 columns x 1 row
        var zoom0 = definition.TileMatrices.First(m => m.Id == "0");
        zoom0.MatrixWidth.Should().Be(2);
        zoom0.MatrixHeight.Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}")]
    public async Task GetDatasetTileset_WorldCRS84Quad_ReturnsTilesetMetadata()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/tiles/WorldCRS84Quad?collections=0");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.TileMatrixSetId.Should().Be("WorldCRS84Quad");
        tileset.Crs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
        tileset.DataType.Should().Be("vector");
        tileset.MediaTypes.Should().NotBeNull();
        tileset.MediaTypes!.Value.Should().Contain(MediaTypes.Mvt);
        tileset.MediaTypes!.Value.Should().Contain(MediaTypes.Png);
        tileset.Links.Should().Contain(link => link.Rel == "item" && link.Type == MediaTypes.Mvt);
        tileset.Links.Should().NotContain(link => link.Rel == "item" && link.Type == MediaTypes.Png);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}")]
    public async Task GetCollectionTileset_WorldCRS84Quad_ReturnsTilesetMetadata()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WorldCRS84Quad");

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Json);

        var tileset = await response.Content.ReadFromJsonAsync<TileSet>();
        tileset.Should().NotBeNull();
        tileset!.TileMatrixSetId.Should().Be("WorldCRS84Quad");
        tileset.Crs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WorldCRS84Quad_WithCrs4326_ReturnsTile()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WorldCRS84Quad/0/0/0?crs=EPSG:4326");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Mvt);
        bytes.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WorldCRS84Quad_WithInvalidCrs_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WorldCRS84Quad/0/0/0?crs=EPSG:3857");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/conformance")]
    public async Task GetConformance_IncludesPngConformanceClass()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/conformance");

        response.Be200Ok();

        var conformance = await response.Content.ReadFromJsonAsync<ConformanceDeclaration>();
        conformance.Should().NotBeNull();

        var classes = conformance!.ConformsTo.ToArray();
        classes.Should().Contain("http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/png");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_SpatialExtent_UsesCrs84()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0");

        response.Be200Ok();

        var collection = await response.Content.ReadFromJsonAsync<CollectionInfo>();
        var spatial = collection!.Extent!.Spatial;
        spatial.Should().NotBeNull();
        spatial!.Crs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
        spatial.BoundingBox.Should().ContainSingle().Which.Should().Equal(-123, 37, -122, 38);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_Wgs84Layer_AdvertisesCrs84AsStorageCrs()
    {
        var featuresResponse = await _fixture.Client.GetAsync("/ogc/features/collections/0");
        featuresResponse.Be200Ok();
        var featuresCollection = await featuresResponse.Content.ReadFromJsonAsync<CollectionInfo>();
        featuresCollection.Should().NotBeNull();
        featuresCollection!.StorageCrs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");

        var tilesResponse = await _fixture.Client.GetAsync("/ogc/tiles/collections/0");
        tilesResponse.Be200Ok();
        var tilesCollection = await tilesResponse.Content.ReadFromJsonAsync<CollectionInfo>();
        tilesCollection.Should().NotBeNull();
        tilesCollection!.StorageCrs.Should().Be("http://www.opengis.net/def/crs/OGC/1.3/CRS84");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    public async Task GetCollection_WithStringCollectionId_ReturnsCollection()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/Test%20Layer");

        response.Be200Ok();

        var collection = await response.Content.ReadFromJsonAsync<CollectionInfo>();
        collection.Should().NotBeNull();
        collection!.Title.Should().Be("Test Layer");
        var selfHref = collection.Links.Single(link => link.Rel == "self").Href;
        selfHref.Should().Contain("/ogc/tiles/collections/Test%20Layer");
        selfHref.Should().NotContain("/ogc/tiles/collections/Test Layer");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles")]
    public async Task GetCollectionTilesets_IncludesBothTileMatrixSets()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0/tiles");

        response.Be200Ok();

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();

        var tmsIds = tilesets!.Tilesets.Select(t => t.TileMatrixSetId).Distinct().ToArray();
        tmsIds.Should().Contain("WebMercatorQuad");
        tmsIds.Should().Contain("WorldCRS84Quad");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles")]
    public async Task GetCollectionTilesets_WithStringCollectionId_IncludesBothTileMatrixSets()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/Test%20Layer/tiles");

        response.Be200Ok();

        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets.Should().NotBeNull();

        var tmsIds = tilesets!.Tilesets.Select(t => t.TileMatrixSetId).Distinct().ToArray();
        tmsIds.Should().Contain("WebMercatorQuad");
        tmsIds.Should().Contain("WorldCRS84Quad");
        tilesets.Links.Should().NotBeNull();
        var links = tilesets.Links!.Value;
        links.Should().OnlyContain(link => !link.Href.Contains("/ogc/tiles/collections/Test Layer", StringComparison.Ordinal));
        links.Should().Contain(link => link.Href.Contains("/ogc/tiles/collections/Test%20Layer", StringComparison.Ordinal));
        tilesets.Tilesets.SelectMany(tileset => tileset.Links)
            .Should()
            .OnlyContain(link => !link.Href.Contains("/ogc/tiles/collections/Test Layer", StringComparison.Ordinal));
    }

    private async Task<long> InsertPointAsync(double lon, double lat, string name)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (
                @layerId,
                ST_SetSRID(ST_MakePoint(@lon, @lat), 4326),
                jsonb_build_object('name', @name)
            )
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("lon", lon);
        command.Parameters.AddWithValue("lat", lat);
        command.Parameters.AddWithValue("name", name);

        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }
}
