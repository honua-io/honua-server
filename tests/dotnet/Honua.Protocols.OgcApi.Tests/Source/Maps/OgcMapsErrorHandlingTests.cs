// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;

using FluentAssertions;

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[Collection("Database.OgcApiTiles")]
[Protocol(TestProtocols.OgcApiMaps)]
// Every case only renders or reads with GET on the shared default host, so one host serves them all.
public sealed class OgcMapsErrorHandlingTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture = fixture;
    private const int TestLayerId = 0;
    private const int NonExistentLayerId = 99999;

    #region Collection ID Validation

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_NonIntegerCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/not-a-number/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_EmptyCollectionId_ReturnsBadRequestOrNotFound()
    {
        // Empty path segment may be handled by routing
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections//map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_FloatCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/1.5/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_NegativeCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/-1/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_NonExistentCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{NonExistentLayerId}/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_InvalidBboxCrs_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?bbox=-180,-90,180,90&bbox-crs=EPSG:notvalid&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_InvalidBackgroundColor_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?bbox=-180,-90,180,90&bgcolor=red&transparent=false&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_TransparentParameter_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?bbox=-180,-90,180,90&transparent=true&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        bitmap.Should().NotBeNull();
        bitmap.Width.Should().Be(256);
        bitmap.Height.Should().Be(128);
        bitmap.GetPixel(0, 0).Alpha.Should().Be(0, "transparent=true must leave uncovered background pixels fully transparent");
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task GetMapTileSets_NonIntegerCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/abc/map/tiles");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task GetMapTileSets_NegativeCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/-1/map/tiles");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task GetMapTileSets_NonExistentCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{NonExistentLayerId}/map/tiles");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region Dataset Map - Collections Parameter

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_MissingCollections_ReturnsMapOrAccessError()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/map?bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.OK,
            HttpStatusCode.NotFound,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_EmptyCollections_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/map?collections=&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_CollectionsWithMalformedDelimiter_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections={TestLayerId},&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_AllUnknownCollectionIds_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/map?collections=abc,def,ghi&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_MixedValidUnknownIds_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections=abc,{TestLayerId}&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_NegativeCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/map?collections=-1&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_NonExistentCollections_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections={NonExistentLayerId}&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_CollectionsExceedLimit_ReturnsBadRequest()
    {
        var collections = string.Join(",", Enumerable.Range(1, 101));
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections={collections}&bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("maximum of 100 collections");
    }

    #endregion

    #region Styled Map Validation

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/styles/{styleId}/map")]
    public async Task GetStyledMap_NonIntegerCollectionId_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/collections/abc/styles/default/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/styles/{styleId}/map")]
    public async Task GetStyledMap_NonExistentCollection_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{NonExistentLayerId}/styles/default/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region Error Response Content

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_ErrorResponse_DoesNotExposeInternalDetails()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{NonExistentLayerId}/map?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotBeNullOrWhiteSpace();
        content.Should().NotContain("Exception");
        content.Should().NotContain("StackTrace");
        content.Should().NotContain("ConnectionString");
        content.Should().NotContain("NpgsqlConnection");
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_ErrorResponse_DoesNotExposeInternalDetails()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/maps/map?bbox=-180,-90,180,90&bbox-crs=EPSG:notvalid&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotBeNullOrWhiteSpace();
        content.Should().NotContain("Exception");
        content.Should().NotContain("StackTrace");
        content.Should().NotContain("ConnectionString");
        content.Should().NotContain("NpgsqlConnection");
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    [SecurityTest]
    public async Task GetDatasetMap_ProtectedCollection_Returns401ForAnonymousAnd403ForUnauthorizedUser()
    {
        const string referer = "https://ogcapi-maps-dataset-auth.example/";
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await fixture.InitializeAsync();
        fixture.UpdateV2ResourceMetadata(
            TestLayerId,
            accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["maps-reader"] });

        var path = $"/ogc/maps/map?collections={TestLayerId}&bbox=-180,-90,180,90&width=64&height=64";
        using var anonymousClient = fixture.CreateClient();
        using var anonymous = await anonymousClient.GetAsync(path);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, await anonymous.Content.ReadAsStringAsync());

        var token = (await fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest("viewer-user", "viewer-user", null, ["maps-viewer"], PortalTokenClientType.Referer, referer, DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None)).Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Referrer = new Uri(referer);
        using var unauthorizedClient = fixture.CreateClient();
        using var forbidden = await unauthorizedClient.SendAsync(request);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden, await forbidden.Content.ReadAsStringAsync());
    }

    #endregion
}
