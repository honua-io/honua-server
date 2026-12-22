// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.IdentityManagement)]
public class UserManagementEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "user-mgmt-admin-key";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public UserManagementEndpointsTests()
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

        // Seed test users. The registered IUserStore is the durable PostgresUserStore in
        // the fixture host — its records live in the shared honua.managed_users
        // table, so seeding is an upsert that restores the baseline before every test.
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        await SeedUserAsync(store, new ManagedUser
        {
            UserId = "user-1",
            DisplayName = "Test User One",
            Email = "user1@example.com",
            ProvisioningSource = "oidc",
            Roles = ["viewer"],
        });
        await SeedUserAsync(store, new ManagedUser
        {
            UserId = "user-2",
            DisplayName = "Test User Two",
            Email = "user2@example.com",
            ProvisioningSource = "scim",
            Roles = ["editor"],
        });
    }

    private static async Task SeedUserAsync(IUserStore store, ManagedUser user)
    {
        switch (store)
        {
            case InMemoryUserStore inMemory:
                inMemory.Seed(user);
                break;
            case Honua.Db.Postgres.Features.Identity.PostgresUserStore postgres:
                await postgres.SeedAsync(user);
                break;
            default:
                throw new InvalidOperationException(
                    $"No test seeding path for IUserStore implementation '{store.GetType().Name}'.");
        }
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users")]
    public async Task ListUsers_WithAdminAuth_ReturnsUsers()
    {
        var response = await _client.GetAsync("/api/v1/admin/users");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<UserListResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.True(result.Data.TotalCount >= 2);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users")]
    public async Task ListUsers_FilterBySource_ReturnsFiltered()
    {
        var response = await _client.GetAsync("/api/v1/admin/users?source=oidc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<UserListResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.All(result.Data.Users, u => Assert.Equal("oidc", u.ProvisioningSource));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users/{id}")]
    public async Task GetUser_ExistingId_ReturnsUserDetails()
    {
        var response = await _client.GetAsync("/api/v1/admin/users/user-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<UserResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal("user-1", result.Data.UserId);
        Assert.Equal("Test User One", result.Data.DisplayName);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users/{id}")]
    public async Task GetUser_NonExistentId_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/api/v1/admin/users/nonexistent");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/users/{id}/roles")]
    public async Task UpdateUserRoles_ValidRequest_ReturnsUpdatedUser()
    {
        var request = new UpdateUserRolesRequest { Roles = ["admin", "editor"] };
        var response = await _client.PutAsJsonAsync("/api/v1/admin/users/user-1/roles", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<UserResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Contains("admin", result.Data.Roles);
        Assert.Contains("editor", result.Data.Roles);

        var fetched = await _client.GetFromJsonAsync<ApiResponse<UserResponse>>("/api/v1/admin/users/user-1", _jsonOptions);
        Assert.NotNull(fetched?.Data);
        Assert.Contains("admin", fetched!.Data!.Roles);
        Assert.Contains("editor", fetched.Data.Roles);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/users/{id}/roles")]
    [Endpoint("DELETE /api/v1/admin/users/{id}")]
    public async Task OperationalWriteKey_CannotGrantRolesOrDeleteUsers()
    {
        // Changing user roles or deprovisioning a user requires full-admin credential
        // authority; an admin:write operational key gets 403 and keeps read access.
        var keyResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/api-keys",
            new CreateAdminApiKeyRequest { Name = "operational-identity-key", Permissions = ["admin:read", "admin:write", "read:*"] },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var operational = JsonSerializer.Deserialize<ApiResponse<AdminApiKeySecretResponse>>(
            await keyResponse.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
        using var operationalClient = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", operational.Key));

        var grant = await operationalClient.PutAsJsonAsync(
            "/api/v1/admin/users/user-1/roles", new UpdateUserRolesRequest { Roles = ["admin"] }, _jsonOptions);
        var delete = await operationalClient.DeleteAsync("/api/v1/admin/users/user-2");

        Assert.Equal(HttpStatusCode.Forbidden, grant.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        var user = await _client.GetFromJsonAsync<ApiResponse<UserResponse>>("/api/v1/admin/users/user-1", _jsonOptions);
        Assert.DoesNotContain("admin", user!.Data!.Roles);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/admin/users/user-2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operationalClient.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/users/{id}/roles")]
    public async Task UpdateUserRoles_NonExistentUser_ReturnsNotFound()
    {
        var request = new UpdateUserRolesRequest { Roles = ["viewer"] };
        var response = await _client.PutAsJsonAsync("/api/v1/admin/users/nonexistent/roles", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/users/{id}/roles")]
    public async Task UpdateUserRoles_OverlongRole_ReturnsBadRequestWithoutChangingRoles()
    {
        var request = new UpdateUserRolesRequest { Roles = [new string('r', 257)] };
        var response = await _client.PutAsJsonAsync("/api/v1/admin/users/user-1/roles", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        Assert.Equal(["viewer"], (await store.GetUserAsync("user-1"))!.Roles);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/users/{id}")]
    public async Task DeleteUser_ExistingId_ReturnsSuccess()
    {
        var response = await _client.DeleteAsync("/api/v1/admin/users/user-2");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Verify deprovisioned (still exists but inactive)
        var getResponse = await _client.GetAsync("/api/v1/admin/users/user-2");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var json = await getResponse.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<UserResponse>>(json, _jsonOptions);
        Assert.False(result?.Data?.IsActive);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users/{id}/effective-permissions")]
    public async Task GetEffectivePermissions_ExistingUser_ReturnsPermissions()
    {
        var response = await _client.GetAsync("/api/v1/admin/users/user-1/effective-permissions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<EffectivePermissionsResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal("user-1", result.Data.UserId);
        Assert.NotEmpty(result.Data.Permissions);
        Assert.All(result.Data.Permissions, permission =>
        {
            Assert.False(string.IsNullOrWhiteSpace(permission.Service));
            Assert.False(string.IsNullOrWhiteSpace(permission.Layer));
            Assert.False(string.IsNullOrWhiteSpace(permission.Operation));
        });
        Assert.DoesNotContain(result.Data.Permissions, permission =>
            string.Equals(permission.Operation, "admin:write", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/users/{id}/effective-permissions")]
    public async Task GetEffectivePermissions_NonExistentUser_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/api/v1/admin/users/nonexistent/effective-permissions");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
