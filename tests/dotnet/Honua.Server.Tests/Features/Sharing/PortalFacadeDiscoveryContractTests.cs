// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Sharing;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class PortalFacadeDiscoveryContractTests(PortalFacadeDiscoveryContractTests.DiscoveryHost host)
    : IClassFixture<PortalFacadeDiscoveryContractTests.DiscoveryHost>
{
    private const string AdminPassword = WebAppFixture.SharedAdminPassword;
    private const string PublicServiceId = "portal-public-svc";
    private const string OrgServiceId = "portal-org-svc";
    private const string PrivateServiceId = "portal-private-svc";

    // The in-process WebApplicationFactory transport leaves Connection.RemoteIpAddress
    // unset. IP-bound token issuance (client=requestip) needs it, so the fixture stamps a
    // fixed loopback IP onto every request exactly as SharingRestTokenTests does.
    private static readonly IPAddress ClientIp = IPAddress.Parse("203.0.113.20");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture = host.Application;

    // One host for the class: every case reads the discovery projection or issues a token
    // of its own, and neither generateToken nor the issuer caps or rate-limits a principal.
    // The stamped client IP is tracked by the failed-attempt gate, so a case that posts bad
    // credentials belongs on a host of its own.
    public sealed class DiscoveryHost : IAsyncLifetime
    {
        public WebAppFixture Application { get; } = new WebAppFixture()
            .ReplaceService<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(BuildGraph()))
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                // Allow the in-process HTTP transport to issue and accept tokens; the
                // production RequireHttps=true default is unaffected.
                builder.UseSetting("Authentication:PortalToken:RequireHttps", "false");
                builder.ConfigureServices(services =>
                    services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(ClientIp)));
            });

        public Task InitializeAsync() => Application.InitializeAsync();

        public Task DisposeAsync() => Application.DisposeAsync();

        private static MetadataV2Graph BuildGraph()
        {
            var graph = new TestMetadataV2GraphBuilder()
                .AddService(
                    PublicServiceId,
                    "Public Basemap",
                    protocols: [ServiceProtocols.FeatureServer],
                    accessPolicy: new AccessPolicy { AllowAnonymous = true })
                .AddService(
                    OrgServiceId,
                    "Org Operational Layers",
                    protocols: [ServiceProtocols.FeatureServer],
                    // No AllowAnonymous, no role restriction -> any authenticated principal
                    // is allowed, which the projector maps to the "org" access tier.
                    accessPolicy: new AccessPolicy())
                .AddService(
                    PrivateServiceId,
                    "Restricted Parcels",
                    protocols: [ServiceProtocols.FeatureServer],
                    // Role-gated: a named user without "portal-admin" must NOT satisfy this,
                    // proving the "private" tier and that access cannot drift from RBAC.
                    accessPolicy: new AccessPolicy { AllowedRoles = ["portal-admin"] })
                .Build();

            return graph with
            {
                Services = graph.Services.Select(service => service.Metadata.Id == OrgServiceId
                    ? service with { Metadata = service.Metadata with { Publisher = "gis-team", Description = "status:deprecated" } }
                    : service).ToArray(),
            };
        }
    }

    [IntegrationTheory]
    [InlineData(PublicServiceId, true)]
    [InlineData(OrgServiceId, false)]
    [InlineData(PrivateServiceId, false)]
    [Operation(Operations.Security)]
    [Endpoint("GET /rest/admin/{serviceName}.{serviceType}")]
    public async Task AdminProjection_AnonymousCanReadOnlyPublicServices(string serviceId, bool visible)
    {
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync($"/rest/admin/{serviceId}.FeatureServer?f=json");

        if (!visible)
        {
            await response.AssertGeoServicesErrorAsync(404);
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureServer");
        document.RootElement.GetProperty("serviceName").GetString().Should().Be("Public Basemap");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/search")]
    public async Task Search_Anonymous_ProjectsOnlyPublicTier()
    {
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync("/sharing/rest/search?f=json&num=25");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await ReadSearchAsync(response);

        payload.Results.Should().ContainSingle();
        payload.Results[0].Id.Should().Be(PublicServiceId);
        payload.Results[0].Access.Should().Be("public");
        // Org and private tiers must never surface to an anonymous caller.
        payload.Results.Should().NotContain(r => r.Id == OrgServiceId);
        payload.Results.Should().NotContain(r => r.Id == PrivateServiceId);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/search")]
    public async Task Search_WithNamedUserToken_ProjectsPublicAndOrgTiers_NotRoleGatedPrivate()
    {
        using var client = _fixture.CreateClient();
        var token = await IssueNamedUserTokenAsync();

        using var response = await client.GetAsync($"/sharing/rest/search?f=json&num=25&token={token}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await ReadSearchAsync(response);

        var byId = payload.Results.ToDictionary(r => r.Id, r => r.Access);
        // The org tier becomes visible once a named user authenticates, projected as "org".
        byId.Should().ContainKey(OrgServiceId).WhoseValue.Should().Be("org");
        byId.Should().ContainKey(PublicServiceId).WhoseValue.Should().Be("public");
        // The role-gated private item stays hidden: the named user lacks "portal-admin",
        // so the Portal access projection cannot over-report visibility.
        byId.Should().NotContainKey(PrivateServiceId);

        var adminToken = await IssueAdminTokenAsync(client);
        using var adminResponse = await client.GetAsync($"/sharing/rest/search?f=json&num=25&token={adminToken}");
        (await ReadSearchAsync(adminResponse)).Results.Should().Contain(
            r => r.Id == PrivateServiceId, "a full administrator passes every service role list");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/content/items/{id}")]
    public async Task ContentItem_OrgTier_AnonymousGets404_ButNamedUserRoundTrips()
    {
        using var client = _fixture.CreateClient();

        // Anonymous: the org item must not even confirm its existence.
        using var anonResponse = await client.GetAsync($"/sharing/rest/content/items/{OrgServiceId}?f=json");
        await anonResponse.AssertGeoServicesErrorAsync(404);

        // Named user: the same item resolves to a /rest/services FeatureServer URL,
        // tagged with the org access tier.
        var token = await IssueAdminTokenAsync(client);
        using var authResponse = await client.GetAsync($"/sharing/rest/content/items/{OrgServiceId}?f=json&token={token}");

        authResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await authResponse.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("id").GetString().Should().Be(OrgServiceId);
        root.GetProperty("access").GetString().Should().Be("org");
        root.GetProperty("type").GetString().Should().Be("Feature Service");
        var url = root.GetProperty("url").GetString();
        url.Should().Contain("/rest/services/");
        url.Should().EndWith("/FeatureServer");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/content/items/{id}")]
    public async Task ContentItem_RoleGatedPrivate_NamedUserWithoutRoleStillGets404()
    {
        using var client = _fixture.CreateClient();
        var token = await IssueNamedUserTokenAsync();

        using var response = await client.GetAsync($"/sharing/rest/content/items/{PrivateServiceId}?f=json&token={token}");

        // Authenticated but unauthorized: the projector returns null -> 404, never a leak.
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/portals/self")]
    public async Task PortalsSelf_WithNamedUserToken_PopulatesUserBlock()
    {
        using var client = _fixture.CreateClient();
        var token = await IssueAdminTokenAsync(client);

        using var response = await client.GetAsync($"/sharing/rest/portals/self?f=json&token={token}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        // Fields the desktop GSR client's "Add Portal" reads to confirm a portal connection.
        root.GetProperty("isPortal").GetBoolean().Should().BeTrue();
        root.GetProperty("portalName").GetString().Should().NotBeNullOrWhiteSpace();
        root.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();

        root.TryGetProperty("user", out var user).Should().BeTrue();
        user.ValueKind.Should().Be(JsonValueKind.Object);
        user.GetProperty("username").GetString().Should().Be("admin");
        user.GetProperty("role").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/community/self")]
    public async Task CommunitySelf_WithNamedUserToken_ReturnsUserDocument()
    {
        using var client = _fixture.CreateClient();
        var token = await IssueAdminTokenAsync(client);

        using var response = await client.GetAsync($"/sharing/rest/community/self?f=json&token={token}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("username").GetString().Should().Be("admin");
        root.GetProperty("role").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /sharing/rest/generateToken")]
    public async Task GenerateToken_EmitsExpiryAsUnixMilliseconds()
    {
        using var client = _fixture.CreateClient();
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("username", "admin"),
            new KeyValuePair<string, string>("password", AdminPassword),
            new KeyValuePair<string, string>("client", "requestip"),
            new KeyValuePair<string, string>("f", "json"),
        });
        var issuedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var response = await client.PostAsync("/sharing/rest/generateToken", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await ReadTokenAsync(response);
        payload.Token.Should().NotBeNullOrWhiteSpace();
        payload.Ssl.Should().BeTrue();

        // The canonical ArcGIS shape is Unix *milliseconds*. A client that reads this
        // as seconds (or a server that emits seconds) breaks desktop and mobile GSR clients, so assert
        // the value is unambiguously a millisecond timestamp: it must be far larger than
        // the same instant expressed in seconds, and land within a day of "now".
        var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        payload.Expires.Should().BeGreaterThan(issuedAtMs);
        payload.Expires.Should().BeGreaterThan(nowSeconds * 1000L,
            "the ArcGIS token 'expires' field is Unix milliseconds, not seconds");
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(payload.Expires);
        (expiresAt - DateTimeOffset.UtcNow).Should().BeLessThan(TimeSpan.FromDays(1));
    }

    private async Task<string> IssueAdminTokenAsync(HttpClient client)
    {
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("username", "admin"),
            new KeyValuePair<string, string>("password", AdminPassword),
            // IP-bound token (RemoteIpStartupFilter stamps a stable client IP) so the
            // follow-up read requests authenticate without carrying a referer each time.
            new KeyValuePair<string, string>("client", "requestip"),
            new KeyValuePair<string, string>("f", "json"),
        });
        using var response = await client.PostAsync("/sharing/rest/generateToken", content);
        response.EnsureSuccessStatusCode();
        var payload = await ReadTokenAsync(response);
        payload.Token.Should().NotBeNullOrWhiteSpace();
        return payload.Token;
    }

    // A signed-in user outside the administrator role and outside "portal-admin".
    private async Task<string> IssueNamedUserTokenAsync()
    {
        var issued = await _fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                "portal-viewer",
                "portal-viewer",
                TenantId: null,
                Roles: ["viewer"],
                PortalTokenClientType.Ip,
                ClientIp.ToString(),
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return issued.Token;
    }

    private static async Task<SearchPayload> ReadSearchAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SearchPayload>(json, JsonOptions)
            ?? throw new InvalidOperationException("Empty search response body.");
    }

    private static async Task<TokenPayload> ReadTokenAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<TokenPayload>(json, JsonOptions)
            ?? throw new InvalidOperationException("Empty token response body.");
    }

    private sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = remoteIp;
                    await nextMiddleware(context).ConfigureAwait(false);
                });
                next(app);
            };
    }

    private sealed record SearchPayload
    {
        public int Total { get; init; }

        public int Start { get; init; }

        public int Num { get; init; }

        public int NextStart { get; init; }

        public ItemPayload[] Results { get; init; } = Array.Empty<ItemPayload>();
    }

    private sealed record ItemPayload
    {
        public string Id { get; init; } = string.Empty;

        public string Type { get; init; } = string.Empty;

        public string Access { get; init; } = string.Empty;
    }

    private sealed record TokenPayload
    {
        public string Token { get; init; } = string.Empty;

        public long Expires { get; init; }

        public bool Ssl { get; init; }
    }

    [IntegrationTheory]
    [InlineData("/sharing/rest?f=json")]
    [InlineData("/sharing/rest/?f=json")]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /sharing/rest")]
    public async Task Server5547_PortalRoot_ReturnsDiscoveryDocument(string path)
    {
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("isPortal").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /sharing/rest/search")]
    [Endpoint("GET /sharing/rest/community/users/{username}")]
    [Endpoint("GET /sharing/rest/content/users/{username}")]
    public async Task Server5548_UserResourcesAndStructuredPostSearch_AreAccepted()
    {
        using var client = _fixture.CreateClient();
        var token = await IssueAdminTokenAsync(client);

        using var community = await client.GetAsync($"/sharing/rest/community/users/admin?f=json&token={token}");
        community.StatusCode.Should().Be(HttpStatusCode.OK);
        using var communityDocument = JsonDocument.Parse(await community.Content.ReadAsStringAsync());
        communityDocument.RootElement.GetProperty("id").GetString().Should().Be("admin");
        communityDocument.RootElement.GetProperty("username").GetString().Should().Be("admin");
        communityDocument.RootElement.TryGetProperty("actorId", out _).Should().BeFalse();
        communityDocument.RootElement.GetProperty("groups").ValueKind.Should().Be(JsonValueKind.Array);

        using var content = await client.GetAsync($"/sharing/rest/content/users/admin?f=json&token={token}");
        content.StatusCode.Should().Be(HttpStatusCode.OK);
        using var contentDocument = JsonDocument.Parse(await content.Content.ReadAsStringAsync());
        contentDocument.RootElement.GetProperty("folders").ValueKind.Should().Be(JsonValueKind.Array);
        contentDocument.RootElement.GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
        // A full administrator passes the private item's role list.
        contentDocument.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).Should().BeEquivalentTo([PublicServiceId, PrivateServiceId]);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["token"] = token,
            ["q"] = $"((type:\"Feature Service\")) -typekeywords:(\"CatalogLayer\" OR \"Elevation 3D Layer\") AND owner: admin AND orgid: 0123456789ABCDEF AND access: public",
            ["start"] = "1",
            ["num"] = "100",
            ["sortField"] = "title",
            ["sortOrder"] = "asc",
        });
        using var search = await client.PostAsync("/sharing/rest/search", form);

        search.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await ReadSearchAsync(search);
        payload.Results.Should().Contain(item => item.Id == PublicServiceId);
    }

    [IntegrationTheory]
    [InlineData("Basemap type:\"Feature Service\"", true, false)]
    [InlineData("\"Public Basemap\" AND type:\"Feature Service\"", true, false)]
    [InlineData("missing type:\"Feature Service\"", false, false)]
    [InlineData("Public Basemap", true, false)]
    [InlineData("status:deprecated", false, true)]
    [InlineData("-status:deprecated", true, false)]
    [InlineData("type:\"Feature Service\" status:deprecated", false, true)]
    [InlineData("owner:admin", true, false)]
    [InlineData("owner:gis-team", true, true)]
    [InlineData("-owner:gis-team", true, false)]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/search")]
    public async Task Search_Clauses_FilterVisibleItems(string query, bool includesPublic, bool includesOrg)
    {
        using var client = _fixture.CreateClient();
        var token = await IssueNamedUserTokenAsync();
        using var response = await client.GetAsync($"/sharing/rest/search?f=json&token={token}&q={Uri.EscapeDataString(query)}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await ReadSearchAsync(response);
        payload.Results.Any(item => item.Id == PublicServiceId).Should().Be(includesPublic);
        payload.Results.Any(item => item.Id == OrgServiceId).Should().Be(includesOrg);
        payload.Results.Should().NotContain(item => item.Id == PrivateServiceId);
    }
}
