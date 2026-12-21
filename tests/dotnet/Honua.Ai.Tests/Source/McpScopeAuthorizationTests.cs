// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Security)]
public sealed partial class McpScopeAuthorizationTests(McpScopeAuthorizationTests.ScopeHost host)
    : IClassFixture<McpScopeAuthorizationTests.ScopeHost>
{
    private const string JsonMediaType = "application/json";
    private const string Issuer = "https://idp.example.com";
    private const string Audience = "honua-mcp-client-id";
    private const string SigningKey = "mcp-scope-test-signing-key-at-least-32-characters-long";

    // honua_list_capabilities authorizes against Catalog/Discover — a lightweight tool that
    // reaches the operator authorization seam before doing any real work.
    private const string DiscoverToolCall =
        """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""";

    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HttpClient _client = host.Fixture.Client;
    private readonly string _catalogReaderRole = host.CatalogReader;

    // Every case mints its own token and the artifact cases store a temporary file of their own, so one
    // host serves them all.
    public sealed class ScopeHost : IAsyncLifetime
    {
        // Role deletion retains the name, so each fixture needs a fresh one.
        internal string CatalogReader { get; } = $"mcp-scope-catalog-{Guid.NewGuid():N}";
        private Guid? _createdRoleId;

        internal WebAppFixture Fixture { get; } = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
            });

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();
            using var scope = Fixture.Services.CreateScope();
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore>();
            var created = await roles.CreateRoleAsync(new RoleDefinition
            {
                Name = CatalogReader,
                Permissions =
                [
                    new PermissionGrant
                    {
                        Service = $"operator:{nameof(OperatorResourceType.Catalog)}",
                        Layer = "*",
                        Operation = nameof(OperatorOperation.Discover),
                    },
                ],
            });
            _createdRoleId = created.RoleId;
        }

        public async Task DisposeAsync()
        {
            if (_createdRoleId is { } roleId)
            {
                using var scope = Fixture.Services.CreateScope();
                var roles = scope.ServiceProvider.GetRequiredService<IRoleStore>();
                await roles.DeleteRoleAsync(roleId);
            }

            await Fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AdminTokenWithMatchingScope_IsAuthorized()
    {
        // The token holds honua.mcp.discover, which permits Catalog/Discover — the operation
        // honua_list_capabilities authorizes against. Grant passes (admin) and scope permits.
        var token = CreateToken(scope: "honua.mcp.discover");

        using var response = await CallAsync(DiscoverToolCall, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse();

        var result = root.GetProperty("result");
        IsToolError(result).Should().BeFalse("a matching scope authorizes the tool");
        result.GetProperty("structuredContent").GetProperty("serverName").GetString()
            .Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AdminTokenWithNarrowerScope_IsDeniedByScopeEvenThoughGrantPasses()
    {
        // The token holds only honua.mcp.execute — NOT discover. The admin role means the grant
        // check passes, so the denial can only come from scope narrowing. This is the central
        // "narrowing cannot escalate, even for a tool that passes a grant check" assertion.
        var token = CreateToken(scope: "honua.mcp.execute");

        using var response = await CallAsync(DiscoverToolCall, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");

        IsToolError(result).Should().BeTrue("honua.mcp.execute does not include Catalog/Discover");
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be(
            "insufficient_scope",
            "a scope denial is a distinct structured reason from a grant permission_denied");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AdminTokenWithNoScope_IsFailClosed()
    {
        // A bearer token with no scope claim is fail-closed: it authorizes nothing, even though
        // the admin grant would allow the operation.
        var token = CreateToken(scope: null);

        using var response = await CallAsync(DiscoverToolCall, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");

        IsToolError(result).Should().BeTrue("a token with no recognized scope is fail-closed");
        result.GetProperty("structuredContent").GetProperty("code").GetString()
            .Should().Be("insufficient_scope");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AdminTokenWithFullScope_IsAuthorized()
    {
        // honua.mcp.full opts the token out of narrowing, so it is bounded only by grants
        // (admin) and the tool is authorized.
        var token = CreateToken(scope: "honua.mcp.full");

        using var response = await CallAsync(DiscoverToolCall, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");

        IsToolError(result).Should().BeFalse("honua.mcp.full permits every operation");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Tier", "Integration")]
    [InlineData("honua.mcp.read", true)]
    [InlineData("honua.mcp.discover", false)]
    [InlineData("unrecognized.scope", false)]
    [InlineData(null, false)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ResourcesRead_ArtifactOwnerIsStillBoundByBearerReadScope(string? scope, bool allowed)
    {
        // The same signed subject owns the artifact and holds the admin role in
        // every case. Only OAuth scope narrowing distinguishes these outcomes.
        var token = CreateToken(scope);
        var bytes = new byte[] { 137, 80, 78, 71 };
        var uri = await StoreBearerArtifactAsync(token, bytes);
        var alias = TemporaryFileResource.UriPrefix + uri[(uri.LastIndexOf('/') + 1)..];
        foreach (var resourceUri in new[] { uri, alias })
        {
            var request = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"resources/read\",\"params\":{\"uri\":"
                + JsonSerializer.Serialize(resourceUri) + "}}";
            using var response = await CallAsync(request, token);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = await ReadJsonAsync(response);
            if (allowed)
            {
                document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
                var content = document.RootElement.GetProperty("result").GetProperty("contents")[1];
                Convert.FromBase64String(content.GetProperty("blob").GetString()!).Should().Equal(bytes);
            }
            else
            {
                document.RootElement.TryGetProperty("result", out _).Should().BeFalse();
                document.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
                    .GetString().Should().Be("insufficient_scope");
            }
        }
    }

    private async Task<string> StoreBearerArtifactAsync(string token, byte[] bytes)
    {
        await using var services = _fixture.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = services.ServiceProvider };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token).ToString();
        var owner = await context.AuthenticateAsync(OidcAuthenticationExtensions.CompositeScheme);
        owner.Succeeded.Should().BeTrue();
        context.User = owner.Principal!;
        var tenantMiddleware = ActivatorUtilities.CreateInstance<TenantContextMiddleware>(
            services.ServiceProvider, (RequestDelegate)(_ => Task.CompletedTask));
        await tenantMiddleware.InvokeAsync(context);
        var store = services.ServiceProvider.GetRequiredService<ITemporaryFileService>();
        return await store.StoreTemporaryFileAsync(bytes, "image/png", principal: context.User);
    }

    private static bool IsToolError(JsonElement result)
        => result.TryGetProperty("isError", out var isError)
            && isError.ValueKind == JsonValueKind.True;

    private async Task<HttpResponseMessage> CallAsync(string body, string bearer)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await _client.SendAsync(request);
    }

    private static string CreateToken(string? scope, string role = "admin")
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new("sub", "operator-123"),
            new("tid", "scope-test-tenant"),
            new("name", "Scope Test User"),
            // Scope-only cases default to admin to isolate OAuth narrowing from role grants.
            new("roles", role),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(60),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }
}
