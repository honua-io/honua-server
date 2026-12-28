// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.RoleManagement)]
public class RoleEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "role-admin-key";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public RoleEndpointsTests()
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
    [Endpoint("GET /api/v1/admin/roles")]
    public async Task ListRoles_WithAdminAuth_ReturnsBuiltInRoles()
    {
        var response = await _client.GetAsync("/api/v1/admin/roles");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<RoleResponse[]>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Contains(result.Data, r => r.Name == "admin" && r.IsBuiltIn);
        Assert.Contains(result.Data, r => r.Name == "viewer" && r.IsBuiltIn);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/roles")]
    public async Task CreateRole_ValidRequest_ReturnsCreated()
    {
        var request = new CreateRoleRequest
        {
            Name = "field-worker",
            Description = "Field data collection role",
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/roles", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal("field-worker", result.Data.Name);
        Assert.False(result.Data.IsBuiltIn);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/roles/{id}")]
    public async Task GetRole_BuiltInRole_ReturnsRole()
    {
        // Known built-in admin role ID
        var adminRoleId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var response = await _client.GetAsync($"/api/v1/admin/roles/{adminRoleId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal("admin", result.Data.Name);
        Assert.True(result.Data.IsBuiltIn);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/roles/{id}")]
    public async Task GetRole_NonExistentId_ReturnsNotFound()
    {
        var response = await _client.GetAsync($"/api/v1/admin/roles/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}")]
    public async Task UpdateRole_ValidRequest_ReturnsUpdated()
    {
        // Create a role first
        var createRequest = new CreateRoleRequest { Name = "update-test" };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/roles", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Update
        var updateRequest = new UpdateRoleRequest
        {
            Name = "update-test",
            Description = "Updated description",
        };
        var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/roles/{created!.Data!.RoleId}", updateRequest, _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(json, _jsonOptions);
        Assert.Equal("Updated description", result?.Data?.Description);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/roles/{id}")]
    public async Task DeleteRole_CustomRole_ReturnsSuccess()
    {
        // Create a role first
        var createRequest = new CreateRoleRequest { Name = "delete-test" };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/roles", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Delete
        var roleId = created!.Data!.RoleId;
        var response = await _client.DeleteAsync($"/api/v1/admin/roles/{roleId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var afterDelete = await _client.GetAsync($"/api/v1/admin/roles/{roleId}");
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/roles/{id}")]
    public async Task DeleteRole_BuiltInRole_ReturnsNotFound()
    {
        var adminRoleId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var response = await _client.DeleteAsync($"/api/v1/admin/roles/{adminRoleId}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/roles/{id}/permissions")]
    public async Task GetPermissions_BuiltInRole_ReturnsPermissions()
    {
        var adminRoleId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var response = await _client.GetAsync($"/api/v1/admin/roles/{adminRoleId}/permissions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<PermissionGrantResponse[]>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Contains(result.Data, p => p.Service == "*" && p.Layer == "*" && p.Operation == "*");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    public async Task SetPermissions_ValidRequest_ReturnsUpdatedPermissions()
    {
        // Create a role first
        var createRequest = new CreateRoleRequest { Name = "perm-test" };
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/roles", createRequest, _jsonOptions);
        var created = JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(
            await createResponse.Content.ReadAsStringAsync(), _jsonOptions);

        // Set permissions
        var permRequest = new SetPermissionsRequest
        {
            Permissions =
            [
                new PermissionGrantRequest { Service = WebAppFixture.TestServiceId, Layer = "*", Operation = "read" },
                new PermissionGrantRequest { Service = WebAppFixture.TestServiceId, Layer = "layer-1", Operation = "write" },
            ],
        };

        var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/roles/{created!.Data!.RoleId}/permissions", permRequest, _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<ApiResponse<PermissionGrantResponse[]>>(json, _jsonOptions);

        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        Assert.Equal(2, result.Data.Length);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/roles")]
    [Endpoint("PUT /api/v1/admin/roles/{id}")]
    [Endpoint("DELETE /api/v1/admin/roles/{id}")]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    public async Task OperationalWriteKey_CannotChangeRoles()
    {
        var role = await CreateRoleAsync("operational-target");
        using var operational = await CreateOperationalClientAsync();
        var grants = new SetPermissionsRequest
        {
            Permissions = [new PermissionGrantRequest { Service = "*", Layer = "*", Operation = "*" }],
        };

        var create = await operational.PostAsJsonAsync("/api/v1/admin/roles", new CreateRoleRequest { Name = "operational-new" }, _jsonOptions);
        var update = await operational.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}", new UpdateRoleRequest { Description = "changed" }, _jsonOptions);
        var permissions = await operational.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}/permissions", grants, _jsonOptions);
        var delete = await operational.DeleteAsync($"/api/v1/admin/roles/{role.RoleId}");

        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, permissions.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/admin/roles/{role.RoleId}")).StatusCode);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/roles")]
    [InlineData("scoped-admin-key")]
    [InlineData("Scoped-API-Key")]
    [InlineData("layer-write-key")]
    [InlineData("approved-operation")]
    [InlineData("viewer")]
    [InlineData("agent")]
    public async Task CreateRole_ReservedName_ReturnsBadRequest(string name)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/roles", new CreateRoleRequest { Name = name }, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("reserved", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    [InlineData(WebAppFixture.TestServiceId, "teleport", "operation 'teleport' is not known")]
    [InlineData("no_such_service", "read", "service 'no_such_service' does not exist")]
    public async Task SetPermissions_UnknownOperationOrService_ReturnsBadRequestAndStoresNothing(
        string service, string operation, string expectedMessage)
    {
        var role = await CreateRoleAsync($"grant-typo-{Guid.NewGuid():N}");
        var grants = new SetPermissionsRequest
        {
            Permissions = [new PermissionGrantRequest { Service = service, Layer = "*", Operation = operation }],
        };

        var response = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}/permissions", grants, _jsonOptions);
        var after = JsonSerializer.Deserialize<ApiResponse<PermissionGrantResponse[]>>(
            await (await _client.GetAsync($"/api/v1/admin/roles/{role.RoleId}/permissions")).Content.ReadAsStringAsync(), _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedMessage, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(after!.Data!);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    public async Task SetPermissions_ReservedScopesAndOperatorGrants_AreAccepted()
    {
        var role = await CreateRoleAsync($"reserved-scopes-{Guid.NewGuid():N}");
        var grants = new SetPermissionsRequest
        {
            Permissions =
            [
                new PermissionGrantRequest { Service = "*", Layer = "*", Operation = "query" },
                new PermissionGrantRequest { Service = "__operations__", Layer = "*", Operation = "approve" },
                new PermissionGrantRequest { Service = "operator:*", Layer = "*", Operation = "Discover" },
                new PermissionGrantRequest { Service = "operator:Catalog", Layer = "*", Operation = "read" },
                new PermissionGrantRequest { Service = "console-access", Layer = "*", Operation = "workspace-membership" },
                new PermissionGrantRequest { Service = "console-access", Layer = "alpha", Operation = "query" },
                new PermissionGrantRequest { Service = $" {WebAppFixture.TestServiceId} ", Layer = "*", Operation = " READ " },
            ],
        };

        var response = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}/permissions", grants, _jsonOptions);
        var stored = JsonSerializer.Deserialize<ApiResponse<PermissionGrantResponse[]>>(
            await response.Content.ReadAsStringAsync(), _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(stored!.Data!, grant => grant.Service == WebAppFixture.TestServiceId && grant.Operation == "read");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    public async Task SetPermissions_BuiltInRole_ReturnsBadRequestAndKeepsGrants()
    {
        var roles = JsonSerializer.Deserialize<ApiResponse<RoleResponse[]>>(
            await (await _client.GetAsync("/api/v1/admin/roles")).Content.ReadAsStringAsync(), _jsonOptions);
        var viewerRole = roles!.Data!.Single(role => role.Name == "viewer").RoleId;
        var grants = new SetPermissionsRequest
        {
            Permissions = [new PermissionGrantRequest { Service = "*", Layer = "*", Operation = "*" }],
        };

        var response = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{viewerRole}/permissions", grants, _jsonOptions);
        var after = JsonSerializer.Deserialize<ApiResponse<PermissionGrantResponse[]>>(
            await (await _client.GetAsync($"/api/v1/admin/roles/{viewerRole}/permissions")).Content.ReadAsStringAsync(), _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(after!.Data!, grant => grant.Operation == "*");
    }

    // Several administrators creating the same role at once: one wins, the rest learn it already exists.
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/roles")]
    public async Task CreateRole_SameNameInParallel_CreatesOneAndAnswersConflict()
    {
        var name = $"parallel-role-{Guid.NewGuid():N}";

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            _client.PostAsJsonAsync("/api/v1/admin/roles", new CreateRoleRequest { Name = name }, _jsonOptions)));

        var codes = responses.Select(response => response.StatusCode).ToArray();
        Assert.Equal(1, codes.Count(code => code == HttpStatusCode.Created));
        Assert.All(codes.Where(code => code != HttpStatusCode.Created), code => Assert.Equal(HttpStatusCode.Conflict, code));
    }

    [IntegrationTheory]
    [InlineData("nul\u0000role", null)]
    [InlineData("bell\u0007role", null)]
    [InlineData("control-description", "line\u0000break")]
    [Endpoint("POST /api/v1/admin/roles")]
    public async Task CreateRole_WithControlCharacters_ReturnsBadRequest(string name, string? description)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/roles", new CreateRoleRequest { Name = name, Description = description }, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}")]
    public async Task UpdateRole_InvalidDescription_ReturnsBadRequestAndKeepsRole()
    {
        var role = await CreateRoleAsync($"update-validation-{Guid.NewGuid():N}");

        var nul = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}", new UpdateRoleRequest { Description = "a\u0000b" }, _jsonOptions);
        var tooLong = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}", new UpdateRoleRequest { Description = new string('d', 501) }, _jsonOptions);
        var multiLine = await _client.PutAsJsonAsync($"/api/v1/admin/roles/{role.RoleId}", new UpdateRoleRequest { Description = "first\r\nsecond\tline" }, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, nul.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, multiLine.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}")]
    public async Task UpdateRole_DeletedBetweenReadAndWrite_ReturnsNotFound()
    {
        var roleId = Guid.NewGuid();
        var store = Substitute.For<IRoleStore>();
        store.GetRoleAsync(roleId, Arg.Any<CancellationToken>())
            .Returns(new RoleDefinition { RoleId = roleId, Name = "vanishing-role", Description = "Before delete" });
        store.UpdateRoleDescriptionAsync(roleId, "After delete", Arg.Any<CancellationToken>())
            .Returns((RoleDefinition?)null);

        var fixture = CreateFixtureWithRoleStore(store);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var response = await client.PutAsJsonAsync(
                $"/api/v1/admin/roles/{roleId}",
                new UpdateRoleRequest { Description = "After delete" },
                _jsonOptions);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            await store.DidNotReceive().UpdateRoleAsync(Arg.Any<RoleDefinition>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateFixtureWithRoleStore(IRoleStore store)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoleStore>();
                services.AddSingleton(store);
            });

    private async Task<RoleResponse> CreateRoleAsync(string name)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/roles", new CreateRoleRequest { Name = name }, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return JsonSerializer.Deserialize<ApiResponse<RoleResponse>>(await response.Content.ReadAsStringAsync(), _jsonOptions)!.Data!;
    }

    // An admin:write key holds general admin authority but not credential-management authority.
    private async Task<HttpClient> CreateOperationalClientAsync()
    {
        var keyResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/api-keys",
            new CreateAdminApiKeyRequest { Name = $"operational-role-key-{Guid.NewGuid():N}", Permissions = ["admin:read", "admin:write", "read:*"] },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var key = JsonSerializer.Deserialize<ApiResponse<AdminApiKeySecretResponse>>(
            await keyResponse.Content.ReadAsStringAsync(), _jsonOptions)!.Data!.Key;
        return _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key));
    }
}
