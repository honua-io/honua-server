// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Edr;

[Collection("Database.OgcApiData")]
public sealed class EdrAuthorizationDenialTests
{
    private const string EntitledRole = "catalog-reader";
    private const string Referer = "https://ogcapi-authorization-proof.example/";

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiCoverages)]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_PositionAndCube_RestrictedCollection_ReturnNoSampledValues()
    {
        var rasterStore = CreateEdrRasterStore();
        await using var fixture = CreateFixture(builder => builder.UseSetting(
            "Capabilities:Experimental:serve.ogc-api-edr:Enabled", "true"))
            .ReplaceService(rasterStore);
        await fixture.InitializeAsync();

        // EDR reads the raster dataset published at the canonical test layer (not the co-numbered feature dataset).
        RestrictRasterDataset(
            fixture,
            new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] });

        var entitled = await IssueAsync(fixture, "edr-analyst", EntitledRole);
        var unentitled = await IssueAsync(fixture, "edr-visitor", "unrelated-role");

        const string position = "/edr/collections/0/position?coords=POINT(-122.4%2037.8)";
        const string cube = "/edr/collections/0/cube?bbox=-122.45,37.75,-122.35,37.85";

        // Positive control: the entitled principal reads a real sampled value.
        using (var allowed = await SendAsync(fixture, entitled, position))
        {
            var body = await allowed.Content.ReadAsStringAsync();
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("ranges").EnumerateObject().Should().NotBeEmpty(
                "the entitled caller receives sampled values; body: {0}", body);
        }

        foreach (var url in new[] { position, cube })
        {
            foreach (var (who, token) in new[] { ("an anonymous caller", (string?)null), ("an unentitled principal", unentitled) })
            {
                using var response = await SendAsync(fixture, token, url);
                var body = await response.Content.ReadAsStringAsync();

                response.StatusCode.Should().NotBe(
                    HttpStatusCode.OK,
                    "{0} must not read {1}; body: {2}",
                    who,
                    url,
                    body);
                body.Should().NotContain("\"ranges\"", "{0} must receive no coverage ranges from {1}", who, url);
                body.Should().NotContain("CoverageJSON");
            }
        }

        // The collection is also absent from both anonymous and unentitled listings, and
        // single-collection metadata is refused without disclosing collection details.
        await AssertListingAndMetadataDeniedAsync(fixture, "an anonymous caller", token: null);
        await AssertListingAndMetadataDeniedAsync(fixture, "an unentitled principal", unentitled);
        await AssertListingAndMetadataVisibleAsync(fixture, entitled);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiCoverages)]
    [Operation(Operations.Query)]
    [Endpoint("GET /edr/collections")]
    [Endpoint("GET /edr/collections/{collectionId}")]
    [Endpoint("GET /edr/collections/{collectionId}/position")]
    [Endpoint("GET /edr/collections/{collectionId}/cube")]
    public async Task Edr_QueryToken_AllDiscoveryAndDataRoutesHonorResourceAccess()
    {
        var rasterStore = CreateEdrRasterStore();
        await using var fixture = CreateFixture(builder => builder.UseSetting(
            "Capabilities:Experimental:serve.ogc-api-edr:Enabled", "true"))
            .ReplaceService(rasterStore);
        await fixture.InitializeAsync();

        // EDR reads the raster dataset published at the canonical test layer (not the co-numbered feature dataset).
        RestrictRasterDataset(
            fixture,
            new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] });

        var entitled = Uri.EscapeDataString(await IssueAsync(fixture, "edr-query-reader", EntitledRole));
        var unentitled = Uri.EscapeDataString(await IssueAsync(fixture, "edr-query-visitor", "unrelated-role"));

        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Referrer = new Uri(Referer);

        await AssertQueryTokenDiscoveryAccessAsync(client, entitled, unentitled);
        await AssertQueryTokenDataAccessAsync(client, entitled, unentitled);
    }

    private static async Task AssertListingAndMetadataDeniedAsync(WebAppFixture fixture, string who, string? token)
    {
        using var collections = await SendAsync(fixture, token, "/edr/collections");
        collections.StatusCode.Should().Be(HttpStatusCode.OK, "{0} may list visible collections", who);
        (await collections.Content.ReadAsStringAsync()).Should().NotContain(
            "\"id\":\"0\"", "{0} must not discover the restricted collection", who);

        using var collection = await SendAsync(fixture, token, "/edr/collections/0");
        var collectionBody = await collection.Content.ReadAsStringAsync();
        collection.StatusCode.Should().NotBe(
            HttpStatusCode.OK, "{0} must not read metadata for the restricted collection; body: {1}", who, collectionBody);
        collectionBody.Should().NotContain("parameter_names");
    }

    private static async Task AssertListingAndMetadataVisibleAsync(WebAppFixture fixture, string token)
    {
        using var collections = await SendAsync(fixture, token, "/edr/collections");
        collections.StatusCode.Should().Be(HttpStatusCode.OK);
        (await collections.Content.ReadAsStringAsync()).Should().Contain("\"id\":\"0\"");

        using var collection = await SendAsync(fixture, token, "/edr/collections/0");
        collection.StatusCode.Should().Be(HttpStatusCode.OK);
        (await collection.Content.ReadAsStringAsync()).Should().Contain("parameter_names");
    }

    private static async Task AssertQueryTokenDiscoveryAccessAsync(
        HttpClient client,
        string entitled,
        string unentitled)
    {
        using var entitledList = await client.GetAsync($"/edr/collections?token={entitled}");
        entitledList.StatusCode.Should().Be(HttpStatusCode.OK);
        (await entitledList.Content.ReadAsStringAsync()).Should().Contain("\"id\":\"0\"");

        using var unentitledList = await client.GetAsync($"/edr/collections?token={unentitled}");
        unentitledList.StatusCode.Should().Be(HttpStatusCode.OK);
        (await unentitledList.Content.ReadAsStringAsync()).Should().NotContain("\"id\":\"0\"");

        using var entitledMeta = await client.GetAsync($"/edr/collections/0?token={entitled}");
        entitledMeta.StatusCode.Should().Be(HttpStatusCode.OK);
        (await entitledMeta.Content.ReadAsStringAsync()).Should().Contain("parameter_names");

        using var unentitledMeta = await client.GetAsync($"/edr/collections/0?token={unentitled}");
        unentitledMeta.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await unentitledMeta.Content.ReadAsStringAsync()).Should().NotContain("parameter_names");
    }

    private static async Task AssertQueryTokenDataAccessAsync(
        HttpClient client,
        string entitled,
        string unentitled)
    {
        foreach (var path in new[]
        {
            "/edr/collections/0/position?coords=POINT(-122.4%2037.8)",
            "/edr/collections/0/cube?bbox=-122.45,37.75,-122.35,37.85",
        })
        {
            using var allowed = await client.GetAsync($"{path}&token={entitled}");
            var allowedBody = await allowed.Content.ReadAsStringAsync();
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody);
            allowedBody.Should().Contain("\"ranges\"");

            using var denied = await client.GetAsync($"{path}&token={unentitled}");
            var deniedBody = await denied.Content.ReadAsStringAsync();
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, deniedBody);
            deniedBody.Should().NotContain("\"ranges\"");
            deniedBody.Should().NotContain("CoverageJSON");
        }
    }

    private static void RestrictRasterDataset(WebAppFixture fixture, AccessPolicy accessPolicy)
        => fixture.MutateV2Graph(graph => graph with
        {
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id == "res-image-test"
                    ? resource with { AccessPolicy = accessPolicy }
                    : resource),
            ],
        });

    private static WebAppFixture CreateFixture(Action<IWebHostBuilder> configure)
        => new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            // Displace the development-authentication bypass, which would otherwise make every
            // caller an admin and the access gate under test unreachable.
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            configure(builder);
        });

    private static async Task<string> IssueAsync(WebAppFixture fixture, string principalId, string role)
        => (await fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                principalId,
                principalId,
                TenantId: null,
                Roles: [role],
                PortalTokenClientType.Referer,
                Referer,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None)).Token;

    private static async Task<HttpResponseMessage> SendAsync(WebAppFixture fixture, string? token, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Referrer = new Uri(Referer);
        }

        // A dedicated client: the fixture's shared client carries an admin X-API-Key.
        using var client = fixture.CreateClient();
        return await client.SendAsync(request);
    }

    private static IRasterStore CreateEdrRasterStore()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = CoverageDepthRasterStore.CreateRasterInfo(902, width: 64, height: 64, pixelSize: 0.003125);

        rasterStore.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(null));
        rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(raster));
        rasterStore.GetExtentAsync(
                WebAppFixture.TestLayerId,
                raster.Id,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterExtent?>(raster.Extent));
        rasterStore.IdentifyAsync(
                WebAppFixture.TestLayerId,
                raster.Id,
                Arg.Any<double>(),
                Arg.Any<double>(),
                Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new PixelValueResult
            {
                X = call.ArgAt<double>(2),
                Y = call.ArgAt<double>(3),
                Srid = 4326,
                HasData = true,
                BandValues = new Dictionary<int, object?> { [1] = 11d },
            }));

        return rasterStore;
    }
}
