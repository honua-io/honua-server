// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class LicensedH3AppFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerH3TileTests : IClassFixture<LicensedH3AppFixture>
{
    private readonly WebAppFixture _fixture;

    public FeatureServerH3TileTests(LicensedH3AppFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    public async Task H3Tile_WithoutTheDatabaseExtension_ReturnsNotImplementedProblem()
    {
        foreach (var query in new[] { "", "?resolution=5" })
        {
            var response = await _fixture.Client.GetAsync(
                $"/tiles/{WebAppFixture.TestLayerId}/h3/5/16/11.mvt{query}");

            response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
            (await response.Content.ReadAsStringAsync()).Should().Contain("h3-pg");
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    public async Task H3Tile_InvalidResolution_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/tiles/{WebAppFixture.TestLayerId}/h3/5/16/11.mvt?resolution=99");

        // Binary vector tile routes return real HTTP 400 + problem+json (never HTTP 200 JSON).
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    public async Task H3Tile_InvalidCoords_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/tiles/{WebAppFixture.TestLayerId}/h3/5/999/999.mvt");

        // Binary vector tile routes return real HTTP 400 + problem+json (never HTTP 200 JSON).
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    public async Task H3Tile_NonExistentLayer_ReturnsRealNotFound()
    {
        // /tiles is not a GSR protocol surface, so layer-not-found must be a real HTTP
        // 404 + problem+json, not the GeoServices 200-envelope.
        var response = await _fixture.Client.GetAsync("/tiles/999999/h3/5/16/11.mvt");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }
}
