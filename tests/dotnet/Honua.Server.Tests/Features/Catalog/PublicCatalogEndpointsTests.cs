// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Catalog.PublicCatalogEndpointTestHelpers;

namespace Honua.Server.Tests.Features.Catalog;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Query)]
public sealed class PublicCatalogEndpointsTests
{
    [IntegrationTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/catalog")]
    [Endpoint("GET /api/v1/catalog/services/{serviceId}")]
    public async Task Search_AccessIsolation_AnonymousSignedInAndEntitledCallersSeeExactVisibleItemsAndFacets()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();
        ConfigureAccessIsolationGraph(fixture);

        var unentitledToken = await IssueTokenAsync(fixture, "signed-in-visitor", "unrelated-role");
        var entitledToken = await IssueTokenAsync(fixture, "entitled-analyst", EntitledRole);

        await AssertAnonymousCatalogIsolationAsync(fixture);
        await AssertSignedInCatalogIsolationAsync(fixture, unentitledToken);
        await AssertEntitledCatalogVisibilityAsync(fixture, entitledToken);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/catalog")]
    [Endpoint("GET /api/v1/catalog/services/{serviceId}")]
    public async Task SearchAndServiceDetail_FiltersProtocolLinksBboxDatetimeAndPaging_WorkEndToEnd()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();
        ConfigureAccessIsolationGraph(fixture);

        var entitledToken = await IssueTokenAsync(fixture, "catalog-full", EntitledRole);

        await AssertFilteredSearchAsync(fixture, entitledToken);
        await AssertServiceDetailProtocolLinksAsync(fixture);
        await AssertCursorPagingAndValidationAsync(fixture, entitledToken);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/catalog")]
    [Endpoint("GET /api/v1/catalog/services/{serviceId}")]
    public async Task RuntimePublicCatalogDisabled_ClosesAnonymousCatalogWithoutRestart()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();
        ConfigureAccessIsolationGraph(fixture);

        using var admin = fixture.CreateClient(client =>
            client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword));

        using var before = await SendGetAsync(fixture, null, "/api/v1/catalog");
        before.StatusCode.Should().Be(HttpStatusCode.OK);

        await DisablePublicCatalogAsync(admin);

        using var closedList = await SendGetAsync(fixture, null, "/api/v1/catalog");
        closedList.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var closedInvalidQuery = await SendGetAsync(fixture, null, "/api/v1/catalog?type=bad");
        closedInvalidQuery.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var closedDetail = await SendGetAsync(fixture, null, "/api/v1/catalog/services/svc-public");
        closedDetail.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var signedIn = await SendGetAsync(fixture, await IssueTokenAsync(fixture, "member", "reader"), "/api/v1/catalog");
        signedIn.StatusCode.Should().Be(HttpStatusCode.OK);

        await EnablePublicCatalogAsync(admin);

        using var reopened = await SendGetAsync(fixture, null, "/api/v1/catalog");
        reopened.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task AssertAnonymousCatalogIsolationAsync(WebAppFixture fixture)
    {
        using var response = await SendGetAsync(fixture, null, "/api/v1/catalog");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.Vary.Should().Contain("Authorization");

        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        var ids = ReadItemIds(data);
        ids.Should().Contain("svc-public").And.Contain("pub-public").And.Contain("folder-public")
            .And.NotContain("svc-org").And.NotContain("pub-org")
            .And.NotContain("svc-secret").And.NotContain("pub-secret").And.NotContain("folder-secret");
        body.Should().NotContain("Secret Operations").And.NotContain("Classified Ops");
        data.GetProperty("totalMatched").GetInt32().Should().Be(ids.Length);
        ReadFacetValues(data, "owners").Should().NotContain("Secret Team");
        ReadFacetValues(data, "folders").Should().NotContain("SecretFolder");
        ReadFacetValues(data, "tags").Should().NotContain("secret-only-tag");

        using var detail = await SendGetAsync(fixture, null, "/api/v1/catalog/services/svc-secret");
        detail.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await detail.Content.ReadAsStringAsync()).Should().NotContain("Secret Operations");
    }

    private static async Task AssertSignedInCatalogIsolationAsync(WebAppFixture fixture, string token)
    {
        using var response = await SendGetAsync(fixture, token, "/api/v1/catalog");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        ReadItemIds(data).Should().Contain("svc-public").And.Contain("svc-org").And.Contain("pub-org")
            .And.NotContain("svc-secret").And.NotContain("pub-secret").And.NotContain("folder-secret");
        ReadFacetValues(data, "owners").Should().NotContain("Secret Team");

        using var detail = await SendGetAsync(fixture, token, "/api/v1/catalog/services/svc-secret");
        detail.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task AssertEntitledCatalogVisibilityAsync(WebAppFixture fixture, string token)
    {
        using var response = await SendGetAsync(fixture, token, "/api/v1/catalog");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        ReadItemIds(data).Should().Contain("svc-public").And.Contain("svc-org")
            .And.Contain("svc-secret").And.Contain("pub-secret").And.Contain("folder-secret");
        ReadFacetValues(data, "owners").Should().Contain("Secret Team");
        ReadFacetValues(data, "folders").Should().Contain("SecretFolder");

        using var detail = await SendGetAsync(fixture, token, "/api/v1/catalog/services/svc-secret");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task AssertFilteredSearchAsync(WebAppFixture fixture, string token)
    {
        const string url = "/api/v1/catalog?q=parcels&type=service&protocol=ogc-api-features&folder=PublicFolder"
            + "&tag=civic&owner=Public+GIS&bbox=-122.6,37.6,-122.2,37.9&datetime=2025-06-01T00:00:00Z";
        using var filtered = await SendGetAsync(fixture, token, url);
        var body = await filtered.Content.ReadAsStringAsync();
        filtered.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        ReadItemIds(doc.RootElement.GetProperty("data")).Should().Equal(["svc-public"]);
    }

    private static async Task AssertServiceDetailProtocolLinksAsync(WebAppFixture fixture)
    {
        using var response = await SendGetAsync(fixture, null, "/api/v1/catalog/services/svc-public");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        var service = doc.RootElement.GetProperty("data");
        service.GetProperty("title").GetString().Should().Be("Public Parcels Service");
        service.GetProperty("folderPath").GetString().Should().Be("PublicFolder");

        var protocols = service.GetProperty("protocols").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        protocols.Should().Contain(ServiceProtocols.FeatureServer).And.Contain(ServiceProtocols.MapServer)
            .And.Contain(ServiceProtocols.OgcFeatures).And.Contain(ServiceProtocols.OgcApiTiles)
            .And.Contain(ServiceProtocols.OgcApiMaps).And.Contain(ServiceProtocols.Wms)
            .And.Contain(ServiceProtocols.Wmts).And.Contain(ServiceProtocols.Stac)
            .And.NotContain(ServiceProtocols.Wfs20);

        var hrefs = service.GetProperty("protocolLinks").EnumerateArray()
            .Select(static l => l.GetProperty("href").GetString()!)
            .ToArray();
        hrefs.Should().Contain(h => h.EndsWith("/rest/services/PublicFolder/PublicParcels/FeatureServer", StringComparison.Ordinal));
        hrefs.Should().Contain(h => h.EndsWith("/ogc/features", StringComparison.Ordinal));
        hrefs.Should().Contain(h => h.EndsWith("/ogc/tiles", StringComparison.Ordinal));
        hrefs.Should().Contain(h => h.EndsWith("/ogc/maps", StringComparison.Ordinal));
        hrefs.Should().Contain(h => h.EndsWith("/stac", StringComparison.Ordinal));
        hrefs.Should().Contain(h => h.Contains("/ogc/services/PublicParcels/wms?service=WMS&request=GetCapabilities", StringComparison.Ordinal));
    }

    private static async Task AssertCursorPagingAndValidationAsync(WebAppFixture fixture, string token)
    {
        using var page1 = await SendGetAsync(fixture, token, "/api/v1/catalog?limit=2");
        page1.StatusCode.Should().Be(HttpStatusCode.OK);
        using var page1Doc = JsonDocument.Parse(await page1.Content.ReadAsStringAsync());
        var page1Data = page1Doc.RootElement.GetProperty("data");
        var page1Ids = ReadItemIds(page1Data);
        page1Ids.Should().HaveCount(2);

        var cursor = page1Data.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNullOrEmpty();

        using var page2 = await SendGetAsync(fixture, token, $"/api/v1/catalog?limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        page2.StatusCode.Should().Be(HttpStatusCode.OK);
        using var page2Doc = JsonDocument.Parse(await page2.Content.ReadAsStringAsync());
        ReadItemIds(page2Doc.RootElement.GetProperty("data")).Should().NotIntersectWith(page1Ids);

        using var invalid = await SendGetAsync(fixture, null, "/api/v1/catalog?bbox=bad-bbox");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static Task DisablePublicCatalogAsync(HttpClient admin)
        => UpdateServerSettingsAsync(admin, """{"publicCatalogEnabled":false}""");

    private static Task EnablePublicCatalogAsync(HttpClient admin)
        => UpdateServerSettingsAsync(admin, """{"publicCatalogEnabled":true}""");

    private static async Task UpdateServerSettingsAsync(HttpClient admin, string payload)
    {
        using var resp = await admin.PutAsync(
            "/api/v1/admin/server/settings",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
