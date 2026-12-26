// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.GetMetadata)]
public sealed class McpSurfaceHardeningTests
{
    private const string Issuer = "https://auth.example.com";
    private const string PublicBaseUrl = "https://mcp.example.com";
    private const string Rfc8707ResourceAudience = PublicBaseUrl + "/mcp";
    private const string SigningKey = "test-signing-key-for-rfc8707-mcp-surface-hardening-32bytes";

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task ProtocolsEnabled_NarrowedAllowlist_Returns404ForDisabledAnd200ForEnabled()
    {
        var fixture = CreateBaseFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Protocols:Enabled", "ogc-api");
                builder.UseSetting("ServeApiDocs", "true");
            });

        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateClient();

            (await client.GetAsync("/ogc/features")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.GetAsync("/rest/services")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/stac")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/odata")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var initReq = BuildInitializeRequest();
            (await client.SendAsync(initReq)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            await AssertDisabledProtocolOmittedFromDiscoveryAndOpenApiAsync(client);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task McpEnabledFalse_Returns404ForMcpAndMetadataEvenWithBearerHeader()
    {
        var fixture = CreateOidcFixture()
            .ConfigureWebHost(builder => builder.UseSetting("Mcp:Enabled", "false"));

        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateClient();

            using var unauthReq = BuildInitializeRequest();
            (await client.SendAsync(unauthReq)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            using var badBearerReq = BuildInitializeRequest("not-a-valid-jwt");
            (await client.SendAsync(badBearerReq)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var metadata = await client.GetAsync("/.well-known/oauth-protected-resource/mcp");
            metadata.StatusCode.Should().Be(HttpStatusCode.NotFound);

            var capResp = await client.GetAsync("/api/v1/capabilities/manifest");
            capResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await capResp.Content.ReadAsStringAsync());
            FindTransportAvailable(doc.RootElement, "mcp").Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task RequireAuthForDiscovery_RejectsUnauthenticatedToolsServesMetadataAnonymouslyAndEnforcesRfc8707Audience()
    {
        var fixture = CreateOidcFixture()
            .ConfigureWebHost(builder => builder.UseSetting("Mcp:RequireAuthForDiscovery", "true"));

        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateClient();

            using var unauthInitReq = BuildInitializeRequest();
            var unauthInit = await client.SendAsync(unauthInitReq);
            unauthInit.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            unauthInit.Headers.WwwAuthenticate.Should().Contain(h =>
                string.Equals(h.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase));

            using var unauthToolsReq = BuildToolsListRequest();
            var unauthTools = await client.SendAsync(unauthToolsReq);
            unauthTools.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // RFC 9728 metadata is how a client learns where to sign in, so it stays anonymous.
            var anonymousMetadata = await client.GetAsync("/.well-known/oauth-protected-resource/mcp");
            anonymousMetadata.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var metadata = JsonDocument.Parse(await anonymousMetadata.Content.ReadAsStringAsync()))
            {
                metadata.RootElement.GetProperty("authorization_servers")[0].GetString().Should().Be(Issuer);
            }

            await AssertStrictRfc8707AudienceBindingAsync(client);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task AssertDisabledProtocolOmittedFromDiscoveryAndOpenApiAsync(HttpClient client)
    {
        var capResp = await client.GetAsync("/api/v1/capabilities/manifest");
        capResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var capDoc = JsonDocument.Parse(await capResp.Content.ReadAsStringAsync());
        FindTransportAvailable(capDoc.RootElement, "ogc-http").Should().BeTrue();
        FindTransportAvailable(capDoc.RootElement, "geoservices-rest").Should().BeFalse();
        FindTransportAvailable(capDoc.RootElement, "odata").Should().BeFalse();
        FindTransportAvailable(capDoc.RootElement, "stac").Should().BeFalse();
        FindTransportAvailable(capDoc.RootElement, "mcp").Should().BeFalse();

        (await client.GetAsync("/openapi.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/stac/openapi.json")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/.well-known/oauth-protected-resource/mcp")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var docsResp = await client.GetAsync("/docs");
        docsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var docsHtml = await docsResp.Content.ReadAsStringAsync();
        docsHtml.Should().Contain("/openapi.json");
        docsHtml.Should().NotContain("/stac/openapi.json");
    }

    private static async Task AssertStrictRfc8707AudienceBindingAsync(HttpClient client)
    {
        var validToken = CreateToken("operator-1", Rfc8707ResourceAudience);
        using var preInitMetadataReq = BuildMetadataRequest(validToken);
        (await client.SendAsync(preInitMetadataReq)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var initReq = BuildInitializeRequest(validToken);
        var initResp = await client.SendAsync(initReq);
        initResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = initResp.Headers.GetValues("Mcp-Session-Id").Single();

        using var toolsReq = BuildToolsListRequest(validToken, sessionId);
        var toolsResp = await client.SendAsync(toolsReq);
        toolsResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var postInitMetadataReq = BuildMetadataRequest(validToken);
        (await client.SendAsync(postInitMetadataReq)).StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var badAudience in new[] { "https://other.example.com/mcp", PublicBaseUrl + "/api/v1/admin", string.Empty })
        {
            var badToken = CreateToken("operator-1", badAudience);
            using var badReq = BuildInitializeRequest(badToken);
            (await client.SendAsync(badReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private static HttpRequestMessage BuildMetadataRequest(string bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private static bool FindTransportAvailable(JsonElement root, string transportId) =>
        root.GetProperty("transports").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == transportId)
            .GetProperty("available").GetBoolean();

    private static HttpRequestMessage BuildInitializeRequest(string? bearer = null)
    {
        const string payload = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0.0"}}}""";
        return BuildJsonRpcRequest(payload, bearer, null);
    }

    private static HttpRequestMessage BuildToolsListRequest(string? bearer = null, string? sessionId = null) =>
        BuildJsonRpcRequest("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", bearer, sessionId);

    private static HttpRequestMessage BuildJsonRpcRequest(string json, string? bearer, string? sessionId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(bearer))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (!string.IsNullOrEmpty(sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    private static string CreateToken(string subject, string audience)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim("sub", subject),
            new Claim("name", "Operator"),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: string.IsNullOrEmpty(audience) ? null : audience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static WebAppFixture CreateBaseFixture() =>
        new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Public:BaseUrl", PublicBaseUrl);
            });

    private static WebAppFixture CreateOidcFixture() =>
        CreateBaseFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:ValidateIssuer", "true");
                builder.UseSetting("Oidc:TokenValidation:ValidateAudience", "true");
                builder.UseSetting("Oidc:TokenValidation:ValidateIssuerSigningKey", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:McpAuthorizationProviders:0", "oidc");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Rfc8707ResourceAudience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
            });
}
