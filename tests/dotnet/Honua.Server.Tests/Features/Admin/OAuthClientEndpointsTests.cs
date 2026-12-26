// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class OAuthClientEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "oauth-client-admin-bootstrap-key";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public OAuthClientEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    [Endpoint("DELETE /api/v1/admin/oauth-clients/{id}")]
    public async Task OperationalWriteKey_CannotRegisterOrDeleteOAuthClients()
    {
        // Registering or deleting an OAuth client requires full-admin credential authority;
        // an admin:write operational key gets 403 and keeps read access.
        var keyResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/api-keys",
            new CreateAdminApiKeyRequest { Name = "operational-oauth-key", Permissions = ["admin:read", "admin:write", "read:*"] },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var operational = JsonSerializer.Deserialize<ApiResponse<AdminApiKeySecretResponse>>(
            await keyResponse.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
        using var operationalClient = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", operational.Key));
        var existing = await CreateClientAsync("existing-client", ["client_credentials"], ["features:read"]);

        var register = await operationalClient.PostAsJsonAsync(
            "/api/v1/admin/oauth-clients",
            new CreateOAuthClientRequest
            {
                Name = "operational-client",
                ClientType = "confidential",
                AllowedGrantTypes = ["client_credentials"],
                AllowedScopes = ["features:read"],
            },
            _jsonOptions);
        var delete = await operationalClient.DeleteAsync($"/api/v1/admin/oauth-clients/{existing.Client.Id}");

        Assert.Equal(HttpStatusCode.Forbidden, register.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/admin/oauth-clients/{existing.Client.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operationalClient.GetAsync("/api/v1/admin/oauth-clients")).StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    [Endpoint("GET /api/v1/admin/oauth-clients")]
    public async Task RegisterAndListClient_ReturnsSecretOnlyAtCreation()
    {
        var created = await CreateClientAsync("etl-worker", ["client_credentials"], ["features:read"]);

        Assert.StartsWith("client_", created.Client.ClientId, StringComparison.Ordinal);
        Assert.StartsWith("secret_", created.ClientSecret!, StringComparison.Ordinal);
        Assert.Equal("confidential", created.Client.ClientType);

        var response = await _client.GetAsync("/api/v1/admin/oauth-clients");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        // The secret is returned exactly once (at create); it must never appear in list.
        Assert.DoesNotContain(created.ClientSecret!, json, StringComparison.Ordinal);

        var list = JsonSerializer.Deserialize<ApiResponse<OAuthClientResponse[]>>(json, _jsonOptions);
        Assert.NotNull(list);
        Assert.NotNull(list.Data);
        var listed = Assert.Single(list.Data, client => client.Id == created.Client.Id);
        Assert.Equal("active", listed.Status);
        Assert.Contains("features:read", listed.AllowedScopes);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/oauth-clients/{id}")]
    [Endpoint("DELETE /api/v1/admin/oauth-clients/{id}")]
    public async Task GetAndDeleteClient_RemovesRegistration()
    {
        var created = await CreateClientAsync("deletable", ["client_credentials"], []);

        var get = await _client.GetAsync($"/api/v1/admin/oauth-clients/{created.Client.Id}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var fetched = JsonSerializer.Deserialize<ApiResponse<OAuthClientResponse>>(
            await get.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(fetched?.Data);
        Assert.Equal(created.Client.Id, fetched!.Data!.Id);
        Assert.Equal("deletable", fetched.Data.Name);
        Assert.Equal("active", fetched.Data.Status);

        var delete = await _client.DeleteAsync($"/api/v1/admin/oauth-clients/{created.Client.Id}");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        var afterDelete = await _client.GetAsync($"/api/v1/admin/oauth-clients/{created.Client.Id}");
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/oauth-scopes")]
    [Endpoint("DELETE /api/v1/admin/oauth-scopes/{scope}")]
    public async Task OperationalWriteKey_CannotDefineOrDeleteOAuthScopes()
    {
        var keyResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/api-keys",
            new CreateAdminApiKeyRequest { Name = "operational-scope-key", Permissions = ["admin:read", "admin:write", "read:*"] },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var operational = JsonSerializer.Deserialize<ApiResponse<AdminApiKeySecretResponse>>(
            await keyResponse.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
        using var operationalClient = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", operational.Key));

        var define = await operationalClient.PutAsJsonAsync(
            "/api/v1/admin/oauth-scopes",
            new DefineOAuthScopeRequest { Scope = "operational:widen", Permissions = ["admin"] },
            _jsonOptions);
        var delete = await operationalClient.DeleteAsync("/api/v1/admin/oauth-scopes/features:read");

        Assert.Equal(HttpStatusCode.Forbidden, define.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/oauth-scopes")]
    [Endpoint("GET /api/v1/admin/oauth-scopes")]
    [Endpoint("DELETE /api/v1/admin/oauth-scopes/{scope}")]
    public async Task DefineListDeleteScope_RoundTrips()
    {
        var define = await _client.PutAsJsonAsync(
            "/api/v1/admin/oauth-scopes",
            new DefineOAuthScopeRequest
            {
                Scope = "features:read",
                Description = "Read features",
                Permissions = ["read:*"],
            },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, define.StatusCode);

        var list = await _client.GetFromJsonAsync<ApiResponse<OAuthScopeResponse[]>>(
            "/api/v1/admin/oauth-scopes", _jsonOptions);
        Assert.NotNull(list);
        Assert.NotNull(list.Data);
        var scope = Assert.Single(list.Data, s => s.Scope == "features:read");
        Assert.Contains("read:*", scope.Permissions);

        var delete = await _client.DeleteAsync("/api/v1/admin/oauth-scopes/features:read");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    public async Task RegisterClient_WithInvalidClientType_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/oauth-clients",
            new CreateOAuthClientRequest
            {
                Name = "bad-type",
                ClientType = "machine",
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/callback")]
    [InlineData("/relative/callback")]
    [InlineData("https://app.example.com/cb\r\nX-Injected: 1")]
    [InlineData("https://app.example.com/cb#fragment")]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    public async Task RegisterClient_WithInvalidRedirectUri_ReturnsBadRequest(string redirectUri)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/oauth-clients",
            new CreateOAuthClientRequest
            {
                Name = "valid-client",
                ClientType = "confidential",
                RedirectUris = [redirectUri],
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("client\r\ninjected")]
    [InlineData("client\nline")]
    [InlineData("client\tcontrol")]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    public async Task RegisterClient_WithControlCharactersInName_ReturnsBadRequest(string badName)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/oauth-clients",
            new CreateOAuthClientRequest
            {
                Name = badName,
                ClientType = "confidential",
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("scope\r\ninjected")]
    [InlineData("scope with spaces")]
    [InlineData("<script>")]
    [InlineData("../admin")]
    [InlineData("a\\b")]
    [InlineData("quoted\"scope")]
    [Endpoint("PUT /api/v1/admin/oauth-scopes")]
    public async Task DefineScope_WithInvalidScopeSyntax_ReturnsBadRequest(string badScope)
    {
        var response = await _client.PutAsJsonAsync(
            "/api/v1/admin/oauth-scopes",
            new DefineOAuthScopeRequest
            {
                Scope = badScope,
                Permissions = ["read:*"],
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("services:read", "is not a known permission")]
    [InlineData("write:*", "resource grants must be")]
    [InlineData("read:service-that-does-not-exist", "does not exist")]
    [InlineData("admin:operation:PUT:/api/v1/admin/layers/1", "minted internally")]
    [InlineData("execute:parcels/buffer", "cannot confer an execute grant")]
    [Endpoint("PUT /api/v1/admin/oauth-scopes")]
    public async Task DefineScope_WithPermissionThatConfersNothing_ReturnsBadRequestNamingTheReason(
        string permission, string reason)
    {
        var response = await _client.PutAsJsonAsync(
            "/api/v1/admin/oauth-scopes",
            new DefineOAuthScopeRequest { Scope = "features:refused", Permissions = [permission] },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(reason, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/oauth-clients")]
    public async Task ManagementSurface_RequiresAdminAuthorization()
    {
        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.GetAsync("/api/v1/admin/oauth-clients");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("authorization_code")]
    [InlineData("refresh_token")]
    [Endpoint("POST /api/v1/admin/oauth-clients")]
    public async Task RegisterClient_ScopesWithAUserSignInGrant_ReturnsBadRequest(string grantType)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/oauth-clients",
            new CreateOAuthClientRequest
            {
                Name = "portal-sign-in",
                AllowedGrantTypes = [grantType],
                RedirectUris = ["https://app.example.test/callback"],
                AllowedScopes = ["features:read"],
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("client_credentials", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private async Task<OAuthClientSecretResponse> CreateClientAsync(
        string name,
        IReadOnlyList<string> grantTypes,
        IReadOnlyList<string> scopes)
    {
        var request = new CreateOAuthClientRequest
        {
            Name = name,
            ClientType = "confidential",
            AllowedGrantTypes = grantTypes,
            AllowedScopes = scopes,
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/oauth-clients", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var result = JsonSerializer.Deserialize<ApiResponse<OAuthClientSecretResponse>>(
            await response.Content.ReadAsStringAsync(),
            _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        return result.Data;
    }
}
