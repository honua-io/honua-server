// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed class OgcTilesTileMatrixSetDefaultCatalogTests : IAsyncLifetime
{
    private const string BuiltInTileMatrixSetsSnapshot = """
        [
          {
            "id": "WebMercatorQuad",
            "title": "Web Mercator Quad",
            "uri": "http://www.opengis.net/def/tilematrixset/OGC/1.0/WebMercatorQuad",
            "crs": "http://www.opengis.net/def/crs/EPSG/0/3857",
            "links": [
              { "href": "{base}/ogc/tiles/tileMatrixSets/WebMercatorQuad", "rel": "self", "type": "application/json", "title": "Tile matrix set definition" }
            ]
          },
          {
            "id": "WorldCRS84Quad",
            "title": "World CRS84 Quad",
            "uri": "http://www.opengis.net/def/tilematrixset/OGC/1.0/WorldCRS84Quad",
            "crs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
            "links": [
              { "href": "{base}/ogc/tiles/tileMatrixSets/WorldCRS84Quad", "rel": "self", "type": "application/json", "title": "Tile matrix set definition" }
            ]
          }
        ]
        """;

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // protects=deployments without TileMatrixSets:Catalog see the same tile matrix set list as before the catalogue existed; fails_when=any catalogue grid leaks into the default list or a built-in entry changes; no_claim=the definition documents behind each link
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets")]
    public async Task GetTileMatrixSets_CatalogUnset_MatchesBuiltInSnapshot()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets");

        response.Be200Ok();
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var baseUrl = _fixture.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);
        var expected = JsonNode.Parse(BuiltInTileMatrixSetsSnapshot.Replace("{base}", baseUrl, StringComparison.Ordinal));
        JsonNode.DeepEquals(document["tileMatrixSets"], expected)
            .Should().BeTrue($"the default list must equal the built-in snapshot, got {document["tileMatrixSets"]?.ToJsonString()}");
    }
}
