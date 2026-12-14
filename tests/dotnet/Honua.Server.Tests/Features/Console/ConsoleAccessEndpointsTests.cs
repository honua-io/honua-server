// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Console;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.RoleManagement)]
public sealed class ConsoleAccessEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "console-access-admin-key";
    private const string EnvironmentId = "default";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        });

    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client =>
            client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("roles")]
    [InlineData("members")]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles")]
    [Endpoint("GET /api/v1/console/access/{environmentId}/members")]
    public async Task ConsoleAccess_EnvironmentContract_UsesCanonicalIdentityAndScopes(string endpoint)
    {
        var response = await _client.GetAsync($"/api/v1/console/access/{EnvironmentId}/{endpoint}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(EnvironmentId, data.GetProperty("environmentId").GetString());
        Assert.Equal(EnvironmentId, data.GetProperty("environmentName").GetString());
        Assert.False(data.TryGetProperty("workspaceId", out _));
        Assert.False(data.TryGetProperty("workspaceName", out _));
        if (endpoint == "roles")
        {
            var scopes = data.GetProperty("scopes").EnumerateArray()
                .Select(scope => scope.GetProperty("level").GetString()).ToArray();
            Assert.Equal(new[] { "environment", "content", "layer", "dataset-field" }, scopes);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles")]
    [Endpoint("GET /api/v1/console/access/{environmentId}/members")]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    [Endpoint("PUT /api/v1/console/access/{environmentId}/roles/{roleId}")]
    [Endpoint("DELETE /api/v1/console/access/{environmentId}/roles/{roleId}")]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles/audit")]
    public async Task ConsoleAccess_AdminLifecycle_ProjectsRolesMembersAndAudit()
    {
        var overviewResponse = await _client.GetAsync($"/api/v1/console/access/{EnvironmentId}/roles");
        Assert.Equal(HttpStatusCode.OK, overviewResponse.StatusCode);
        var overview = await ReadAsync<ConsoleRbacOverview>(overviewResponse);
        Assert.Equal(EnvironmentId, overview.EnvironmentId);
        Assert.Contains(overview.Roles, static role => role.Name == "admin" && !role.IsCustom);
        Assert.Contains(overview.Permissions, static permission => permission.Key == "manage-roles");
        Assert.False(overview.CanManageRoles);

        var membersResponse = await _client.GetAsync($"/api/v1/console/access/{EnvironmentId}/members");
        Assert.Equal(HttpStatusCode.OK, membersResponse.StatusCode);
        var membership = await ReadAsync<ConsoleTeamMembership>(membersResponse);
        Assert.Equal(EnvironmentId, membership.EnvironmentId);
        Assert.False(membership.CanInvite);

        var createRequest = new ConsoleRoleWriteRequest
        {
            Name = "dashboard-publisher",
            Description = "Publishes approved dashboards.",
            Grants =
            [
                new ConsolePermissionGrant { Permission = "view-public", Grant = "granted" },
                new ConsolePermissionGrant { Permission = "publish", Grant = "granted" },
            ],
        };
        var createResponse = await _client.PostAsJsonAsync(
            $"/api/v1/console/access/{EnvironmentId}/roles", createRequest, JsonOptions);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await ReadAsync<ConsoleRbacRole>(createResponse);
        Assert.True(created.IsCustom);
        Assert.Contains(created.Grants, static grant => grant.Permission == "publish" && grant.Grant == "granted");
        var roleStore = _fixture.Services.GetRequiredService<IRoleStore>();
        var persistedCreate = Assert.IsType<RoleDefinition>(await roleStore.GetRoleAsync(Guid.Parse(created.Id)));
        Assert.Contains(persistedCreate.Permissions, static grant =>
            grant.Service == "console-access" && grant.Layer == EnvironmentId && grant.Operation == "environment-membership");
        Assert.DoesNotContain(persistedCreate.Permissions, static grant => grant.Operation == "workspace-membership");
        Assert.Contains(persistedCreate.Permissions, static grant => grant.Operation == "query");
        Assert.Contains(persistedCreate.Permissions, static grant => grant.Operation == "approve");
        Assert.DoesNotContain(persistedCreate.Permissions, static grant => grant.Operation == "view-public");

        var updateRequest = createRequest with
        {
            Name = created.Name,
            Description = "Reviews and comments on dashboards.",
            Grants =
            [
                new ConsolePermissionGrant { Permission = "view-public", Grant = "granted" },
                new ConsolePermissionGrant { Permission = "comment", Grant = "granted" },
            ],
        };
        var updateResponse = await _client.PutAsJsonAsync(
            $"/api/v1/console/access/{EnvironmentId}/roles/{created.Id}", updateRequest, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await ReadAsync<ConsoleRbacRole>(updateResponse);
        Assert.Equal(created.Name, updated.Name);
        Assert.Equal("Reviews and comments on dashboards.", updated.Description);
        Assert.Contains(updated.Grants, static grant => grant.Permission == "comment" && grant.Grant == "granted");
        Assert.Contains(updated.Grants, static grant => grant.Permission == "publish" && grant.Grant == "not-granted");
        var persistedUpdate = Assert.IsType<RoleDefinition>(await roleStore.GetRoleAsync(Guid.Parse(created.Id)));
        Assert.Contains(persistedUpdate.Permissions, static grant =>
            grant.Service == "console-access" && grant.Layer == EnvironmentId && grant.Operation == "environment-membership");
        Assert.DoesNotContain(persistedUpdate.Permissions, static grant => grant.Operation == "workspace-membership");
        Assert.Contains(persistedUpdate.Permissions, static grant => grant.Operation == "insert");
        Assert.DoesNotContain(persistedUpdate.Permissions, static grant => grant.Operation == "comment");

        var auditResponse = await _client.GetAsync(
            $"/api/v1/console/access/{EnvironmentId}/roles/audit?pageSize=50");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        var audit = await ReadAsync<ConsoleRoleAuditPage>(auditResponse);
        Assert.Contains(audit.Entries, entry =>
            entry.RoleId == created.Id && entry.Action == "console_access.role.create");
        Assert.Contains(audit.Entries, entry =>
            entry.RoleId == created.Id && entry.Action == "console_access.role.update");

        var deleteResponse = await _client.DeleteAsync(
            $"/api/v1/console/access/{EnvironmentId}/roles/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        var afterDelete = await _client.GetAsync($"/api/v1/console/access/{EnvironmentId}/roles");
        Assert.DoesNotContain((await ReadAsync<ConsoleRbacOverview>(afterDelete)).Roles, role => role.Id == created.Id);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles")]
    public async Task ConsoleAccess_WithoutAdminAuthentication_ReturnsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();
        var response = await anonymous.GetAsync($"/api/v1/console/access/{EnvironmentId}/roles");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles/audit")]
    public async Task ConsoleAccess_RoleAudit_MalformedCursorReturnsBadRequest()
    {
        var response = await _client.GetAsync(
            $"/api/v1/console/access/{EnvironmentId}/roles/audit?cursor=not-a-valid-cursor");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonSerializer.Deserialize<ApiResponse<object>>(
            await response.Content.ReadAsStringAsync(), JsonOptions);
        Assert.NotNull(error);
        Assert.False(error.Success);
        Assert.Contains("cursor", Assert.IsType<string>(error.Message), StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/console/access/{environmentId}/roles/{roleId}")]
    [Endpoint("DELETE /api/v1/console/access/{environmentId}/roles/{roleId}")]
    public async Task ConsoleAccess_RoleMutations_CannotCrossEnvironmentBoundary()
    {
        const string ownerEnvironment = "mutation-owner";
        const string otherEnvironment = "mutation-other";
        var created = await CreateRoleAsync(ownerEnvironment, "owner-only-role");
        var update = new ConsoleRoleWriteRequest
        {
            Name = "cross-environment-update",
            Grants = [],
        };

        var updateResponse = await _client.PutAsJsonAsync(
            $"/api/v1/console/access/{otherEnvironment}/roles/{created.Id}", update, JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, updateResponse.StatusCode);

        var deleteResponse = await _client.DeleteAsync(
            $"/api/v1/console/access/{otherEnvironment}/roles/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, deleteResponse.StatusCode);

        var ownerOverview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{ownerEnvironment}/roles"));
        Assert.Contains(ownerOverview.Roles, role => role.Id == created.Id && role.Name == created.Name);

        var otherOverview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{otherEnvironment}/roles"));
        Assert.DoesNotContain(otherOverview.Roles, role => role.Id == created.Id);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    [InlineData("scoped-api-key")]
    [InlineData("Agent")]
    [InlineData("viewer")]
    public async Task ConsoleAccess_ServerAssignedRoleName_IsTaken(string name)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/console/access/reserved-names/roles",
            new ConsoleRoleWriteRequest { Name = name, Grants = [] },
            JsonOptions);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    [Endpoint("PUT /api/v1/console/access/{environmentId}/roles/{roleId}")]
    public async Task ConsoleAccess_RoleNames_AreGloballyUniqueOnCreate()
    {
        const string firstEnvironment = "name-owner";
        const string secondEnvironment = "name-other";
        const string sharedName = "shared-environment-role";
        var firstRole = await CreateRoleAsync(firstEnvironment, sharedName);

        var createCollision = await _client.PostAsJsonAsync(
            $"/api/v1/console/access/{secondEnvironment}/roles",
            new ConsoleRoleWriteRequest { Name = sharedName.ToUpperInvariant(), Grants = [] },
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, createCollision.StatusCode);
        await AssertRoleNameConflictAsync(createCollision);

        // Permission and description updates preserve the immutable role name.
        var preserveOwnName = await _client.PutAsJsonAsync(
            $"/api/v1/console/access/{firstEnvironment}/roles/{firstRole.Id}",
            new ConsoleRoleWriteRequest { Name = firstRole.Name, Grants = [] },
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, preserveOwnName.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    public async Task ConsoleAccess_ConcurrentDuplicateRoleCreates_ReturnOneCreatedAndOneConflict()
    {
        const string environment = "concurrent-role-name";
        const string roleName = "concurrent-dashboard-reviewer";
        var requests = new[] { roleName, roleName.ToUpperInvariant() }
            .Select(name => _client.PostAsJsonAsync(
                $"/api/v1/console/access/{environment}/roles",
                new ConsoleRoleWriteRequest { Name = name, Grants = [] },
                JsonOptions))
            .ToArray();

        var responses = await Task.WhenAll(requests);

        Assert.Contains(responses, static response => response.StatusCode == HttpStatusCode.Created);
        var conflict = Assert.Single(responses, static response => response.StatusCode == HttpStatusCode.Conflict);
        await AssertRoleNameConflictAsync(conflict);

        var overview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{environment}/roles"));
        Assert.Single(overview.Roles, role =>
            string.Equals(role.Name, roleName, StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/console/access/{environmentId}/roles/{roleId}")]
    public async Task ConsoleAccess_RoleRename_WithExistingAssignment_ReturnsBadRequestWithoutOrphaningMember()
    {
        const string environment = "immutable-role-name";
        var role = await CreateRoleAsync(environment, "assigned-reviewer");
        var userStore = _fixture.Services.GetRequiredService<IScimUserStore>();
        var assignedUser = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "assigned-reviewer@example.test",
            DisplayName = "Assigned Reviewer",
            Roles = [role.Name],
        }));

        var renameResponse = await _client.PutAsJsonAsync(
            $"/api/v1/console/access/{environment}/roles/{role.Id}",
            new ConsoleRoleWriteRequest { Name = "renamed-reviewer", Grants = [] },
            JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, renameResponse.StatusCode);
        var error = JsonSerializer.Deserialize<ApiResponse<object>>(
            await renameResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.NotNull(error);
        Assert.False(error.Success);
        Assert.Contains("cannot be changed", Assert.IsType<string>(error.Message), StringComparison.OrdinalIgnoreCase);

        var overview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{environment}/roles"));
        Assert.Contains(overview.Roles, candidate => candidate.Id == role.Id && candidate.Name == role.Name);
        Assert.DoesNotContain(overview.Roles, static candidate => candidate.Name == "renamed-reviewer");

        var membership = await ReadAsync<ConsoleTeamMembership>(
            await _client.GetAsync($"/api/v1/console/access/{environment}/members"));
        Assert.Contains(membership.Members, member =>
            member.Id == assignedUser.UserId && member.RoleId == role.Id && member.RoleName == role.Name);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}")]
    public async Task AdminRoleUpdate_RenameAssignedConsoleRole_ReturnsBadRequestWithoutOrphaningMember()
    {
        const string environment = "admin-immutable-role-name";
        var role = await CreateRoleAsync(environment, "admin-assigned-reviewer");
        var userStore = _fixture.Services.GetRequiredService<IScimUserStore>();
        var assignedUser = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "admin-assigned-reviewer@example.test",
            DisplayName = "Admin Assigned Reviewer",
            Roles = [role.Name],
        }));

        var renameResponse = await _client.PutAsJsonAsync(
            $"/api/v1/admin/roles/{role.Id}",
            new UpdateRoleRequest { Name = "admin-renamed-reviewer" },
            JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, renameResponse.StatusCode);
        var error = JsonSerializer.Deserialize<ApiResponse<object>>(
            await renameResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.NotNull(error);
        Assert.False(error.Success);
        Assert.Contains("cannot be changed", Assert.IsType<string>(error.Message), StringComparison.OrdinalIgnoreCase);

        var membership = await ReadAsync<ConsoleTeamMembership>(
            await _client.GetAsync($"/api/v1/console/access/{environment}/members"));
        Assert.Contains(membership.Members, member =>
            member.Id == assignedUser.UserId && member.RoleId == role.Id && member.RoleName == role.Name);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/roles/{id}/permissions")]
    public async Task AdminPermissionReplacement_PreservesConsoleEnvironmentOwnership()
    {
        const string environment = "admin-permission-owner";
        var role = await CreateRoleAsync(environment, "admin-permission-reviewer");

        var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/roles/{role.Id}/permissions",
            new SetPermissionsRequest
            {
                Permissions =
                [
                    new PermissionGrantRequest { Service = WebAppFixture.TestServiceId, Layer = "*", Operation = "query" },
                ],
            },
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var overview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{environment}/roles"));
        Assert.Contains(overview.Roles, candidate => candidate.Id == role.Id);
        var roleStore = _fixture.Services.GetRequiredService<IRoleStore>();
        var persisted = Assert.IsType<RoleDefinition>(await roleStore.GetRoleAsync(Guid.Parse(role.Id)));
        Assert.Contains(persisted.Permissions, grant =>
            grant.Service == "console-access" && grant.Layer == environment && grant.Operation == "environment-membership");
        Assert.DoesNotContain(persisted.Permissions, static grant => grant.Operation == "workspace-membership");
        Assert.Contains(persisted.Permissions, static grant =>
            grant.Service == WebAppFixture.TestServiceId && grant.Layer == "*" && grant.Operation == "query");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/access/{environmentId}/roles/audit")]
    public async Task ConsoleAccess_LongEnvironmentId_RetainsMutationAudit()
    {
        var environment = new string('w', 64);
        var role = await CreateRoleAsync(environment, "long-environment-audit-role");

        var audit = await ReadAsync<ConsoleRoleAuditPage>(await _client.GetAsync(
            $"/api/v1/console/access/{environment}/roles/audit?pageSize=50"));

        Assert.Contains(audit.Entries, entry =>
            entry.RoleId == role.Id && entry.Action == "console_access.role.create");
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/console/access/{environmentId}/roles/{roleId}")]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    public async Task ConsoleAccess_DeleteAssignedRole_TombstonesNameAndRemovesPermissions()
    {
        const string ownerEnvironment = "delete-assigned-owner";
        const string otherEnvironment = "delete-assigned-other";
        var role = await CreateRoleAsync(ownerEnvironment, "deleted-assigned-reviewer");
        var userStore = _fixture.Services.GetRequiredService<IScimUserStore>();
        var assignedUser = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "deleted-assigned-reviewer@example.test",
            DisplayName = "Deleted Assigned Reviewer",
            Roles = [role.Name],
        }));

        var delete = await _client.DeleteAsync(
            $"/api/v1/console/access/{ownerEnvironment}/roles/{role.Id}");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        var roleStore = _fixture.Services.GetRequiredService<IRoleStore>();
        var effective = await roleStore.GetEffectivePermissionsAsync(assignedUser.UserId, assignedUser.Roles);
        Assert.Empty(effective.Permissions);

        var regrantedUser = Assert.IsType<ManagedUser>(await userStore.ReplaceUserAsync(
            assignedUser.UserId,
            new ScimUserProvisioning
            {
                UserName = "deleted-assigned-reviewer@example.test",
                DisplayName = assignedUser.DisplayName,
                Active = true,
                Roles = [role.Name.ToUpperInvariant()],
            }));
        effective = await roleStore.GetEffectivePermissionsAsync(regrantedUser.UserId, regrantedUser.Roles);
        Assert.Empty(effective.Permissions);

        var recreate = await _client.PostAsJsonAsync(
            $"/api/v1/console/access/{otherEnvironment}/roles",
            new ConsoleRoleWriteRequest { Name = role.Name.ToUpperInvariant(), Grants = [] },
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, recreate.StatusCode);
        await AssertRoleNameConflictAsync(recreate);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/roles/{id}")]
    [Endpoint("POST /api/v1/console/access/{environmentId}/roles")]
    public async Task AdminRoleDelete_AssignedConsoleRoleAlsoReservesName()
    {
        const string ownerEnvironment = "admin-delete-owner";
        const string otherEnvironment = "admin-delete-other";
        var role = await CreateRoleAsync(ownerEnvironment, "admin-deleted-assigned-reviewer");
        var userStore = _fixture.Services.GetRequiredService<IScimUserStore>();
        _ = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "admin-deleted-assigned-reviewer@example.test",
            DisplayName = "Admin Deleted Assigned Reviewer",
            Roles = [role.Name],
        }));

        var delete = await _client.DeleteAsync($"/api/v1/admin/roles/{role.Id}");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        var recreate = await _client.PostAsJsonAsync(
            $"/api/v1/console/access/{otherEnvironment}/roles",
            new ConsoleRoleWriteRequest { Name = role.Name, Grants = [] },
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, recreate.StatusCode);
        await AssertRoleNameConflictAsync(recreate);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/access/{environmentId}/members")]
    public async Task ConsoleAccess_Members_IncludeBuiltInRolesAndOnlyCustomRolesOfRequestedEnvironment()
    {
        const string firstEnvironment = "members-first";
        const string secondEnvironment = "members-second";
        var firstRole = await CreateRoleAsync(firstEnvironment, "first-environment-member");
        var secondRole = await CreateRoleAsync(secondEnvironment, "second-environment-member");
        var userStore = _fixture.Services.GetRequiredService<IScimUserStore>();
        var firstOnly = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "console-first@example.test",
            DisplayName = "Console First",
            Roles = [firstRole.Name],
        }));
        var secondOnly = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "console-second@example.test",
            DisplayName = "Console Second",
            Roles = [secondRole.Name],
        }));
        var both = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "console-both@example.test",
            DisplayName = "Console Both",
            Roles = [firstRole.Name, secondRole.Name],
        }));
        var builtInOnly = Assert.IsType<ManagedUser>(await userStore.CreateUserAsync(new ScimUserProvisioning
        {
            UserName = "console-global-admin@example.test",
            DisplayName = "Console Global Admin",
            Roles = ["admin"],
        }));

        var firstMembership = await ReadAsync<ConsoleTeamMembership>(
            await _client.GetAsync($"/api/v1/console/access/{firstEnvironment}/members"));
        Assert.Contains(firstMembership.Members, member => member.Id == firstOnly.UserId);
        Assert.Contains(firstMembership.Members, member =>
            member.Id == both.UserId && member.RoleName == firstRole.Name);
        Assert.DoesNotContain(firstMembership.Members, member => member.Id == secondOnly.UserId);
        Assert.Contains(firstMembership.Members, member =>
            member.Id == builtInOnly.UserId && member.RoleName == "admin" && !member.IsCustomRole);

        var secondMembership = await ReadAsync<ConsoleTeamMembership>(
            await _client.GetAsync($"/api/v1/console/access/{secondEnvironment}/members"));
        Assert.Contains(secondMembership.Members, member => member.Id == secondOnly.UserId);
        Assert.Contains(secondMembership.Members, member =>
            member.Id == both.UserId && member.RoleName == secondRole.Name);
        Assert.DoesNotContain(secondMembership.Members, member => member.Id == firstOnly.UserId);
        Assert.Contains(secondMembership.Members, member => member.Id == builtInOnly.UserId);

        var firstOverview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{firstEnvironment}/roles"));
        var secondOverview = await ReadAsync<ConsoleRbacOverview>(
            await _client.GetAsync($"/api/v1/console/access/{secondEnvironment}/roles"));
        Assert.Equal(firstMembership.ActiveCount, firstOverview.MembersAffected);
        Assert.Equal(secondMembership.ActiveCount, secondOverview.MembersAffected);
    }

    private async Task<ConsoleRbacRole> CreateRoleAsync(string environmentId, string name)
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/console/access/{environmentId}/roles",
            new ConsoleRoleWriteRequest
            {
                Name = name,
                Grants = [],
            },
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadAsync<ConsoleRbacRole>(response);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var envelope = JsonSerializer.Deserialize<ApiResponse<T>>(
            await response.Content.ReadAsStringAsync(), JsonOptions);
        Assert.NotNull(envelope);
        Assert.True(envelope.Success, envelope.Message);
        return Assert.IsType<T>(envelope.Data);
    }

    private static async Task AssertRoleNameConflictAsync(HttpResponseMessage response)
    {
        var envelope = JsonSerializer.Deserialize<ApiResponse<object>>(
            await response.Content.ReadAsStringAsync(), JsonOptions);
        Assert.NotNull(envelope);
        Assert.False(envelope.Success);
        var message = Assert.IsType<string>(envelope.Message);
        Assert.Contains("unique across environments", message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTheory]
    [InlineData("view-public", "query")]
    [InlineData("read", "query")]
    [InlineData("comment", "insert")]
    [InlineData("draft", "update")]
    [InlineData("publish", "approve")]
    [InlineData("manage-roles", "admin")]
    [InlineData(" Export ", "export")]
    [InlineData("*", "*")]
    public void ToCanonicalOperation_ConsolePermissionKey_ReturnsExpectedOperation(string permissionKey, string operation)
        => Assert.Equal(operation, ConsoleAccessEndpoints.ToCanonicalOperation(permissionKey));
}
