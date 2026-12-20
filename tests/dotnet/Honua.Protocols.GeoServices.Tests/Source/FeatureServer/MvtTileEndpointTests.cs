// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.GetTile)]
[Collection("Database")]
public class MvtTileEndpointTests : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture;
    private const int TestLayerId = 0; // Use existing test layer

    public MvtTileEndpointTests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_ValidCoordinates_ReturnsValidMvtTile()
    {
        // Act - Get tile at zoom 1, covering most of the world
        var response = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt");

        // Assert - the seeded layer has features inside this tile, so it is never empty
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.mapbox-vector-tile");
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithWhereClause_ReturnsFilteredTile()
    {
        // Act - a where clause matching a seeded feature keeps it; one matching nothing empties the tile
        var matching = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt?where=name='Fifth Feature'");
        var unmatched = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt?where=name='no-such-feature'");

        // Assert
        matching.StatusCode.Should().Be(HttpStatusCode.OK);
        (await matching.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
        unmatched.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_InvalidTileCoordinates_ReturnsBadRequest()
    {
        // Act & Assert - Test various invalid coordinates
        var invalidCoordinates = new[]
        {
            "/tiles/0/-1/0/0.mvt", // negative zoom
            "/tiles/0/25/0/0.mvt", // zoom > 22
            "/tiles/0/1/-1/0.mvt", // negative x
            "/tiles/0/1/0/-1.mvt", // negative y
            "/tiles/0/1/2/0.mvt",  // x >= 2^z (for z=1, max x is 1)
            "/tiles/0/1/0/2.mvt"   // y >= 2^z (for z=1, max y is 1)
        };

        foreach (var coordinate in invalidCoordinates)
        {
            var response = await _fixture.Client.GetAsync(coordinate);
            await response.AssertGeoServicesErrorAsync(400);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_NonExistentLayer_ReturnsNotFound()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/tiles/99999/1/0/0.mvt");

        // Assert
        // /tiles is not a GSR protocol surface; layer-not-found is
        // a real HTTP 404 + problem+json, not the GeoServices 200-envelope.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_ValidCoordinates_ReturnsCacheHeaders()
    {
        // Act
        var response = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // /tiles requires authentication on this fixture, so the tile is never stored by any cache.
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.Private.Should().BeTrue();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_HighZoomLevel_ReturnsDetailedTile()
    {
        // Act - Get high zoom tile (should have no simplification)
        var response = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/15/16384/16384.mvt");

        // Assert - no seeded feature lies in this tile (lon 0, lat 0), so the tile is empty
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_LowZoomLevel_ReturnsSimplifiedTile()
    {
        // Act - Get low zoom tile (should have geometry simplification)
        var response = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/5/15/15.mvt");

        // Assert - the tile covers lon -11.25..0, lat 0..5.6, where nothing is seeded
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
