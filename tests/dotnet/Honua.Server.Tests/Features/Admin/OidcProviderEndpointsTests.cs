// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Server.Features.Admin.Models;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.IdentityManagement)]
public class OidcProviderEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "oidc-admin-key";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public OidcProviderEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                // The OIDC provider admin surface is entitlement-gated (identity.oidc
                // Pro; a second provider needs Enterprise identity.oidc-multi-provider). These
                // CRUD tests accumulate providers in the shared in-memory store, so grant
                // Enterprise; the gate itself is covered by OidcEntitlementGateTests.
                builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [Endpoint("POST /api/v1/admin/oidc/providers")]
    [Endpoint("PUT /api/v1/admin/oidc/providers/{id}")]
    [Endpoint("DELETE /api/v1/admin/oidc/providers/{id}")]
    public async Task AgentAdministrator_CannotChangeIdentityProviders(string method)
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = "Original provider",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "original-client",
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var provider = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await created.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
        var store = _fixture.Services.GetRequiredService<IOidcProviderStore>();
        var before = await store.ListProvidersAsync();
        var key = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "oidc-agent", ["admin", "agent"], null, "test", CancellationToken.None);
        using var agent = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));
        using var request = new HttpRequestMessage(new HttpMethod(method), method == "POST"
            ? "/api/v1/admin/oidc/providers" : $"/api/v1/admin/oidc/providers/{provider.ProviderId}");
        request.Content = JsonContent.Create(new
        {
            name = "Changed provider",
            providerType = "Generic",
            authority = "https://other.example.com",
            clientId = "changed-client",
        });

        using var response = await agent.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before.Count, (await store.ListProvidersAsync()).Count);
        var unchanged = await store.GetProviderAsync(provider.ProviderId);
        Assert.NotNull(unchanged);
        Assert.Equal("Original provider", unchanged.Name);
        Assert.Equal("original-client", unchanged.ClientId);
        Assert.Equal("https://auth.example.com", unchanged.Authority);
    }

    // A key without an admin grant authenticates, but must not read the identity configuration
    // or make the server call out to an identity provider.
    [IntegrationTheory]
    [InlineData("/api/v1/admin/identity/providers")]
    [InlineData("/api/v1/admin/identity/providers/oidc/test")]
    [Endpoint("GET /api/v1/admin/identity/providers")]
    [Endpoint("GET /api/v1/admin/identity/providers/{providerType}/test")]
    public async Task IdentityProviderAdmin_WithNonAdminKey_IsForbidden(string path)
    {
        var key = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "identity-non-admin", ["read:layers"], null, "test", CancellationToken.None);
        using var scoped = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));

        var response = await scoped.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/oidc/providers")]
    public async Task ListProviders_Empty_ReturnsEmptyList()
    {
        var response = await _client.GetAsync("/api/v1/admin/oidc/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse[]>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Empty(result.Data);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oidc/providers")]
    public async Task CreateProvider_ValidRequest_ReturnsCreated()
    {
        var request = new CreateOidcProviderRequest
        {
            Name = "Test Okta",
            ProviderType = "Okta",
            Authority = "https://dev-12345.okta.com",
            ClientId = "test-client-id",
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Equal("Test Okta", result.Data.Name);
        Assert.Equal("Okta", result.Data.ProviderType);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/oidc/providers/{id}")]
    public async Task GetProvider_ExistingId_ReturnsProvider()
    {
        // Create a provider first
        var createRequest = new CreateOidcProviderRequest
        {
            Name = "Get Test",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "client-1",
        };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Get by ID
        var response = await _client.GetAsync($"/api/v1/admin/oidc/providers/{created!.Data!.ProviderId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(json, _jsonOptions);
        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal("Get Test", result.Data.Name);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/oidc/providers/{id}")]
    public async Task GetProvider_NonExistentId_ReturnsNotFound()
    {
        var response = await _client.GetAsync($"/api/v1/admin/oidc/providers/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/oidc/providers/{id}")]
    public async Task UpdateProvider_ValidRequest_ReturnsUpdated()
    {
        // Create first
        var createRequest = new CreateOidcProviderRequest
        {
            Name = "Update Test",
            ProviderType = "AzureAd",
            Authority = "https://login.microsoftonline.com/tenant",
            ClientId = "client-2",
        };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Update
        var updateRequest = new UpdateOidcProviderRequest { Name = "Updated Name" };
        var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{created!.Data!.ProviderId}", updateRequest, _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(json, _jsonOptions);
        Assert.Equal("Updated Name", result?.Data?.Name);

        var fetched = await _client.GetFromJsonAsync<ApiResponse<OidcProviderResponse>>(
            $"/api/v1/admin/oidc/providers/{created.Data.ProviderId}", _jsonOptions);
        Assert.Equal("Updated Name", fetched?.Data?.Name);
        Assert.Equal("https://login.microsoftonline.com/tenant", fetched?.Data?.Authority);
        Assert.Equal("client-2", fetched?.Data?.ClientId);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/oidc/providers/{id}")]
    public async Task DeleteProvider_ExistingId_ReturnsSuccess()
    {
        // Create first
        var createRequest = new CreateOidcProviderRequest
        {
            Name = "Delete Test",
            ProviderType = "Auth0",
            Authority = "https://dev.auth0.com",
            ClientId = "client-3",
        };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Delete
        var response = await _client.DeleteAsync($"/api/v1/admin/oidc/providers/{created!.Data!.ProviderId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Verify gone
        var getResponse = await _client.GetAsync($"/api/v1/admin/oidc/providers/{created.Data.ProviderId}");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://127.0.0.1:8080/")]
    [InlineData("https://169.254.169.254/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://localhost:8443/")]
    [InlineData("ftp://auth.example.com/oidc")]
    [InlineData("https://auth.example.com/\r\nX-Injected: 1")]
    [InlineData("https://auth.example.com/#frag")]
    [InlineData("https://auth.example.com/?tenant=a")]
    [InlineData("https://auth.example.com/realms/x?")]
    [Endpoint("POST /api/v1/admin/oidc/providers")]
    public async Task CreateProvider_WithInvalidOrDisallowedAuthority_ReturnsBadRequest(string authority)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = "Invalid Authority Provider",
            ProviderType = "Generic",
            Authority = authority,
            ClientId = "client-invalid",
        }, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("Provider\r\nInjected")]
    [InlineData("Provider\nLineBreak")]
    [InlineData("Provider\tTab")]
    [Endpoint("POST /api/v1/admin/oidc/providers")]
    [Endpoint("PUT /api/v1/admin/oidc/providers/{id}")]
    public async Task CreateAndUpdateProvider_WithControlCharactersInNameOrInvalidAuthority_ReturnsBadRequest(string badName)
    {
        var createBad = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = badName,
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "client-ctrl",
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, createBad.StatusCode);

        var created = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = "Valid Provider For Update",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "client-valid",
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var provider = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await created.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;

        var updateBadName = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}",
            new UpdateOidcProviderRequest { Name = badName },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, updateBadName.StatusCode);

        var updateBadAuthority = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}",
            new UpdateOidcProviderRequest { Authority = "http://169.254.169.254/" },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, updateBadAuthority.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("https://auth.example.com/#frag")]
    [InlineData("https://auth.example.com/?tenant=a")]
    [Endpoint("PUT /api/v1/admin/oidc/providers/{id}")]
    public async Task UpdateProvider_WithQueryOrFragmentInAuthority_ReturnsBadRequest(string authority)
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = "Issuer Shape Provider",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "client-issuer-shape",
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var provider = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await created.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;

        var update = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}",
            new UpdateOidcProviderRequest { Authority = authority },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("client\nid")]
    [Endpoint("PUT /api/v1/admin/oidc/providers/{id}")]
    public async Task UpdateProvider_WithBlankOrControlClientId_ReturnsBadRequestAndKeepsExistingClientId(string clientId)
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = "ClientId Guard Provider",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "original-client-id",
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var provider = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await created.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;

        var update = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}",
            new UpdateOidcProviderRequest { ClientId = clientId },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        var fetched = await _client.GetFromJsonAsync<ApiResponse<OidcProviderResponse>>(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}", _jsonOptions);
        Assert.Equal("original-client-id", fetched?.Data?.ClientId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oidc/providers/{id}/test")]
    public async Task TestProvider_ExistingId_ReturnsTestResult()
    {
        // Create first
        var createRequest = new CreateOidcProviderRequest
        {
            Name = "Connection Test",
            ProviderType = "Generic",
            Authority = "https://auth.example.com",
            ClientId = "client-4",
            Enabled = true,
        };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Test
        var response = await _client.PostAsync($"/api/v1/admin/oidc/providers/{created!.Data!.ProviderId}/test", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<OidcProviderTestResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal(created.Data.ProviderId, result.Data.ProviderId);

        var fetched = await _client.GetFromJsonAsync<ApiResponse<OidcProviderResponse>>(
            $"/api/v1/admin/oidc/providers/{created.Data.ProviderId}", _jsonOptions);
        Assert.NotNull(fetched?.Data);
        Assert.Equal(result.Data.IsReachable, fetched.Data.IsHealthy);
        Assert.Equal(result.Data.TestedAt, fetched.Data.LastHealthCheck);

        var listed = await _client.GetFromJsonAsync<ApiResponse<OidcProviderResponse[]>>(
            "/api/v1/admin/oidc/providers", _jsonOptions);
        var entry = Assert.Single(listed!.Data!, p => p.ProviderId == created.Data.ProviderId);
        Assert.Equal(result.Data.IsReachable, entry.IsHealthy);
        Assert.Equal(result.Data.TestedAt, entry.LastHealthCheck);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/oidc/providers/{id}/test")]
    [Endpoint("GET /api/v1/admin/oidc/providers/{id}/revisions")]
    [Endpoint("POST /api/v1/admin/oidc/providers/{id}/undo")]
    public async Task TestProvider_DoesNotAddRevisionOrBlockUndoOfPreviousEdit()
    {
        var provider = await CreateProviderWithAuthorityAsync("Revision Test", "https://valid.example.com");
        var updateResponse = await _client.PutAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}",
            new UpdateOidcProviderRequest { Authority = "https://broken.example.invalid" },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        var (beforeCount, latestRevisionId) = await GetRevisionSnapshotAsync(provider.ProviderId);
        var testResponse = await _client.PostAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}/test", null);
        Assert.Equal(HttpStatusCode.OK, testResponse.StatusCode);

        var (afterCount, _) = await GetRevisionSnapshotAsync(provider.ProviderId);
        Assert.Equal(beforeCount, afterCount);

        var undoResponse = await _client.PostAsJsonAsync(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}/undo",
            new { expectedRevisionId = latestRevisionId },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, undoResponse.StatusCode);

        var restored = await _client.GetFromJsonAsync<ApiResponse<OidcProviderResponse>>(
            $"/api/v1/admin/oidc/providers/{provider.ProviderId}", _jsonOptions);
        Assert.Equal("https://valid.example.com", restored!.Data!.Authority);
    }

    private async Task<OidcProviderResponse> CreateProviderWithAuthorityAsync(string name, string authority)
    {
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/oidc/providers", new CreateOidcProviderRequest
        {
            Name = name,
            ProviderType = "Generic",
            Authority = authority,
            ClientId = "client-rev",
            Enabled = true,
        }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        return JsonSerializer.Deserialize<ApiResponse<OidcProviderResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
    }

    private async Task<(int Count, long LatestId)> GetRevisionSnapshotAsync(Guid providerId)
    {
        using var doc = JsonDocument.Parse(
            await _client.GetStringAsync($"/api/v1/admin/oidc/providers/{providerId}/revisions"));
        var data = doc.RootElement.GetProperty("data");
        return (data.GetArrayLength(), data[0].GetProperty("revisionId").GetInt64());
    }
}
