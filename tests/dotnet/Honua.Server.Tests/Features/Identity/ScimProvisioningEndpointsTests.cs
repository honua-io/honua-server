// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.IdentityManagement)]
public partial class ScimProvisioningEndpointsTests : IAsyncLifetime
{
    private const string ScimToken = "scim-integration-bearer-token-32-characters";
    private const string ScimOidcIssuer = "https://issuer.example.com";
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public ScimProvisioningEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                // SCIM provisioning is an Enterprise entitlement; grant it so these
                // tests keep exercising the SCIM machinery itself (the gate has its own tests
                // in IdentityEntitlementGateTests).
                builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
                builder.UseSetting("Scim:BearerToken", ScimToken);
                builder.UseSetting("Scim:OidcIssuer", ScimOidcIssuer);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c =>
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ScimToken));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_ValidRequest_ProvisionsUser()
    {
        var response = await _client.PostAsJsonAsync("/scim/v2/Users", new
        {
            userName = "alice@example.com",
            externalId = "oidc|alice",
            displayName = "Alice Example",
            active = true,
            emails = new[] { new { value = "alice@example.com", primary = true } },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var user = await ReadAsync(response);
        Assert.Equal("alice@example.com", user.GetProperty("userName").GetString());
        Assert.True(user.GetProperty("active").GetBoolean());

        // Provisioned user is visible to the shared identity store with source "scim".
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var managed = await store.GetUserAsync("alice@example.com");
        Assert.NotNull(managed);
        Assert.Equal("scim", managed!.ProvisioningSource);
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_WithoutExternalId_ReturnsInvalidValue()
    {
        var response = await _client.PostAsJsonAsync("/scim/v2/Users", new
        {
            userName = "missing-subject@example.com",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ReadAsync(response);
        Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
        Assert.Contains("externalId", error.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_WithExternalId_RoundTripsAndResolvesByStableSubject()
    {
        // The IdP-owned externalId (conventionally the OIDC subject) must persist,
        // round-trip on the SCIM resource, and resolve the SAME managed record as the
        // userName — deferred security snapshots capture the OIDC subject, not the SCIM
        // userName.
        var response = await _client.PostAsJsonAsync("/scim/v2/Users", new
        {
            userName = "subject-user@example.com",
            externalId = "auth0|abc123",
            displayName = "Subject User",
            active = true,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var user = await ReadAsync(response);
        Assert.Equal("auth0|abc123", user.GetProperty("externalId").GetString());

        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var bySubject = await store.GetUserAsync("auth0|abc123");
        Assert.NotNull(bySubject);
        Assert.Equal("subject-user@example.com", bySubject!.UserId);
        Assert.Equal(ScimOidcIssuer, bySubject.ExternalIssuer);
        Assert.NotNull(await store.GetUserByPrincipalIdAsync("auth0|abc123", ScimOidcIssuer));
        Assert.Null(await store.GetUserByPrincipalIdAsync("auth0|abc123", "https://other.example.com"));
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_OverlongPersistedFields_ReturnInvalidValue()
    {
        object[] invalidUsers =
        [
            new { userName = new string('u', 257) },
            new { userName = "long-external@example.com", externalId = new string('s', 257) },
            new { userName = "long-display@example.com", displayName = new string('d', 513) },
            new { userName = "long-email@example.com", emails = new[] { new { value = new string('e', 321), primary = true } } },
        ];

        foreach (var invalidUser in invalidUsers)
        {
            var response = await _client.PostAsJsonAsync("/scim/v2/Users", invalidUser);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await ReadAsync(response);
            Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
        }
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_DuplicateUserName_ReturnsConflict()
    {
        await CreateUserAsync("dup@example.com");
        var response = await _client.PostAsJsonAsync("/scim/v2/Users", new
        {
            userName = "dup@example.com",
            externalId = "oidc|dup-duplicate",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    public async Task ListUsers_ValidBearer_DoesNotPermitStorage()
    {
        // SCIM validates its static bearer entirely inside Authenticate()
        // without attaching a principal to HttpContext.User, so a successful response must
        // not read as anonymous to the shared authentication cache policy.
        var response = await _client.GetAsync("/scim/v2/Users");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.CacheControl);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    public async Task ListUsers_WithUserNameFilter_ReturnsMatch()
    {
        await CreateUserAsync("filter-me@example.com");
        await CreateUserAsync("other@example.com");

        var response = await _client.GetAsync("/scim/v2/Users?filter=userName%20eq%20%22filter-me@example.com%22");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.Equal(1, body.GetProperty("totalResults").GetInt32());
        var resources = body.GetProperty("Resources");
        Assert.Equal("filter-me@example.com", resources[0].GetProperty("userName").GetString());
    }

    // An identity provider probing for an existing account must never read the unfiltered list as a match.
    [IntegrationTheory]
    [InlineData("/scim/v2/Users", "externalId eq \"not-a-user\"")]
    [InlineData("/scim/v2/Users", "userName co \"bystander\"")]
    [InlineData("/scim/v2/Users", "userName eq \"bystander@example.com\" and active eq true")]
    [InlineData("/scim/v2/Users", "emails[type eq \"work\"]")]
    [InlineData("/scim/v2/Groups", "id eq \"x\" and members[value eq \"y\"]")]
    [InlineData("/scim/v2/Groups", "externalId eq \"not-a-group\"")]
    [InlineData("/scim/v2/Users", "userName eq \"\"")]
    [InlineData("/scim/v2/Groups", "displayName eq \"\"")]
    [InlineData("/scim/v2/Groups", "urn:ietf:params:scim:schemas:core:2.0:User:displayName eq \"x\"")]
    [Endpoint("GET /scim/v2/Users")]
    [Endpoint("GET /scim/v2/Groups")]
    public async Task List_WithUnsupportedFilter_ReturnsInvalidFilterWithoutResources(string path, string filter)
    {
        await CreateUserAsync($"bystander-{Guid.NewGuid():N}@example.com");

        var response = await _client.GetAsync($"{path}?filter={Uri.EscapeDataString(filter)}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ReadAsync(response);
        Assert.Equal("invalidFilter", error.GetProperty("scimType").GetString());
        Assert.False(error.TryGetProperty("Resources", out _));
    }

    [IntegrationTheory]
    [InlineData("USERNAME EQ \"quote\\\"d@example.com\"", "quote\"d@example.com")]
    [InlineData("  userName   eq   plain@example.com  ", "plain@example.com")]
    [InlineData("urn:ietf:params:scim:schemas:core:2.0:User:userName eq \"urn@example.com\"", "urn@example.com")]
    [Endpoint("GET /scim/v2/Users")]
    public async Task ListUsers_WithEqFilterVariants_ReturnsOnlyTheMatch(string filter, string userName)
    {
        await CreateUserAsync(userName);
        await CreateUserAsync($"bystander-{Guid.NewGuid():N}@example.com");

        var response = await _client.GetAsync($"/scim/v2/Users?filter={Uri.EscapeDataString(filter)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal(1, body.GetProperty("totalResults").GetInt32());
        Assert.Equal(userName, body.GetProperty("Resources")[0].GetProperty("userName").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users/{id}")]
    public async Task GetUser_Existing_ReturnsUser()
    {
        await CreateUserAsync("get-me@example.com");
        var response = await _client.GetAsync("/scim/v2/Users/get-me@example.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await ReadAsync(response);
        Assert.Equal("get-me@example.com", user.GetProperty("id").GetString());
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_UpdatesAttributes()
    {
        await CreateUserAsync("replace@example.com");
        var response = await _client.PutAsJsonAsync("/scim/v2/Users/replace@example.com", new
        {
            userName = "replace@example.com",
            displayName = "Renamed Person",
            active = true,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await ReadAsync(response);
        Assert.Equal("Renamed Person", user.GetProperty("displayName").GetString());
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_SetActiveFalse_RevokesExistingRoles()
    {
        const string userName = "put-deactivate@example.com";
        await CreateUserAsync(userName);
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        await store.UpdateUserRolesAsync(userName, ["editor"]);

        var response = await _client.PutAsJsonAsync($"/scim/v2/Users/{userName}", new
        {
            userName,
            active = false,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var managed = await store.GetUserAsync(userName);
        Assert.False(managed!.IsActive);
        Assert.Empty(managed.Roles);
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_DeactivationOrExternalIdChange_RevokesPortalOAuthRefreshTokens()
    {
        const string userName = "put-revoke-refresh@example.com";
        await CreateUserAsync(userName);
        var oauthStore = _fixture.Services.GetRequiredService<PortalOAuthStore>();
        var issuedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        var originalKey = $"{ScimOidcIssuer}|oidc|{userName}";

        Assert.False(await oauthStore.IsPrincipalRefreshRevokedAsync(originalKey, issuedAt, CancellationToken.None));

        var rebindResponse = await _client.PutAsJsonAsync($"/scim/v2/Users/{userName}", new
        {
            userName,
            externalId = "oidc|rebound-subject",
            active = true,
        });
        Assert.Equal(HttpStatusCode.OK, rebindResponse.StatusCode);
        Assert.True(await oauthStore.IsPrincipalRefreshRevokedAsync(originalKey, issuedAt, CancellationToken.None));
        Assert.True(await oauthStore.IsPrincipalRefreshRevokedAsync($"{ScimOidcIssuer}|oidc|rebound-subject", issuedAt, CancellationToken.None));

        var afterRebind = DateTimeOffset.UtcNow.AddSeconds(-1);
        var deactivateResponse = await _client.PutAsJsonAsync($"/scim/v2/Users/{userName}", new
        {
            userName,
            externalId = "oidc|rebound-subject",
            active = false,
        });
        Assert.Equal(HttpStatusCode.OK, deactivateResponse.StatusCode);
        Assert.True(await oauthStore.IsPrincipalRefreshRevokedAsync($"{ScimOidcIssuer}|oidc|rebound-subject", afterRebind, CancellationToken.None));
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_OverlongExternalId_ReturnsInvalidValue()
    {
        await CreateUserAsync("replace-invalid@example.com");
        var response = await _client.PutAsJsonAsync("/scim/v2/Users/replace-invalid@example.com", new
        {
            userName = "replace-invalid@example.com",
            externalId = new string('s', 257),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ReadAsync(response);
        Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
    }

    [IntegrationTest]
    [Endpoint("PATCH /scim/v2/Users/{id}")]
    public async Task PatchUser_SetActiveFalse_DeprovisionsUser()
    {
        await CreateUserAsync("patch@example.com");
        var response = await _client.PatchAsync("/scim/v2/Users/patch@example.com", JsonContent.Create(new
        {
            Operations = new[] { new { op = "replace", path = "active", value = false } },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await ReadAsync(response);
        Assert.False(user.GetProperty("active").GetBoolean());

        // Deactivation revokes access in the underlying store.
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var managed = await store.GetUserAsync("patch@example.com");
        Assert.False(managed!.IsActive);
    }

    [IntegrationTest]
    [Endpoint("DELETE /scim/v2/Users/{id}")]
    public async Task DeleteUser_RevokesAccess()
    {
        await CreateUserAsync("delete@example.com");
        var response = await _client.DeleteAsync("/scim/v2/Users/delete@example.com");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var managed = await store.GetUserAsync("delete@example.com");
        Assert.False(managed!.IsActive);
        Assert.Empty(managed.Roles);
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Groups")]
    [Endpoint("GET /scim/v2/Groups")]
    public async Task CreateGroup_WithMembers_MapsRoleToMembers()
    {
        await CreateUserAsync("member@example.com");

        var response = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = "editor",
            members = new[] { new { value = "member@example.com" } },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        // The member receives the group's role (group displayName == role name).
        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var managed = await store.GetUserAsync("member@example.com");
        Assert.Contains("editor", managed!.Roles, StringComparer.OrdinalIgnoreCase);

        var list = await _client.GetAsync("/scim/v2/Groups");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
    }

    [IntegrationTest]
    [SecurityTest]
    [Endpoint("POST /scim/v2/Groups")]
    [Endpoint("DELETE /scim/v2/Groups/{id}")]
    public async Task CreateGroup_WithAdminDisplayName_GrantsRoleAndRejectsCaseDuplicate()
    {
        await CreateUserAsync("scim-admin-boundary@example.com");

        var created = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = "admin",
            members = new[] { new { value = "scim-admin-boundary@example.com" } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var groupId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var duplicate = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = "ADMIN",
            members = Array.Empty<object>(),
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var store = _fixture.Services.GetRequiredService<IUserStore>();
        var granted = await store.GetUserAsync("scim-admin-boundary@example.com");
        Assert.Contains("admin", granted!.Roles, StringComparer.OrdinalIgnoreCase);

        var deleted = await _client.DeleteAsync($"/scim/v2/Groups/{groupId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var revoked = await store.GetUserAsync("scim-admin-boundary@example.com");
        Assert.DoesNotContain("admin", revoked!.Roles, StringComparer.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Groups")]
    [Endpoint("PUT /scim/v2/Groups/{id}")]
    [Endpoint("PATCH /scim/v2/Groups/{id}")]
    public async Task GroupWrites_OverlongPersistedFields_ReturnInvalidValue()
    {
        var overlongDisplayName = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = new string('g', 257),
        });
        await AssertInvalidValueAsync(overlongDisplayName);

        var create = await _client.PostAsJsonAsync("/scim/v2/Groups", new { displayName = "length-validation" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var groupId = (await ReadAsync(create)).GetProperty("id").GetString()!;

        var overlongPutMember = await _client.PutAsJsonAsync($"/scim/v2/Groups/{groupId}", new
        {
            displayName = "length-validation",
            members = new[] { new { value = new string('m', 257) } },
        });
        await AssertInvalidValueAsync(overlongPutMember);

        var overlongPatchMember = await _client.PatchAsync($"/scim/v2/Groups/{groupId}", JsonContent.Create(new
        {
            Operations = new[]
            {
                new { op = "add", path = "members", value = new[] { new { value = new string('p', 257) } } },
            },
        }));
        await AssertInvalidValueAsync(overlongPatchMember);
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Groups/{id}")]
    public async Task ReplaceGroup_DuplicateDisplayName_ReturnsConflict()
    {
        var first = await _client.PostAsJsonAsync("/scim/v2/Groups", new { displayName = "rename-source" });
        var second = await _client.PostAsJsonAsync("/scim/v2/Groups", new { displayName = "rename-target" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var firstId = (await ReadAsync(first)).GetProperty("id").GetString()!;

        var response = await _client.PutAsJsonAsync($"/scim/v2/Groups/{firstId}", new
        {
            displayName = "rename-target",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await ReadAsync(response);
        Assert.Equal("uniqueness", error.GetProperty("scimType").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Groups/{id}")]
    [Endpoint("PUT /scim/v2/Groups/{id}")]
    [Endpoint("PATCH /scim/v2/Groups/{id}")]
    [Endpoint("DELETE /scim/v2/Groups/{id}")]
    public async Task GroupLifecycle_MembershipChanges_SyncRoles()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var userName = $"g-user-{suffix}@example.com";
        var groupName = $"analysts-{suffix}";
        await CreateUserAsync(userName);

        // Create empty group.
        var createResp = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = groupName,
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var groupId = (await ReadAsync(createResp)).GetProperty("id").GetString()!;

        // GET it.
        var getResp = await _client.GetAsync($"/scim/v2/Groups/{groupId}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        // PATCH add member => role granted.
        var patchAdd = await _client.PatchAsync($"/scim/v2/Groups/{groupId}", JsonContent.Create(new
        {
            Operations = new[]
            {
                new { op = "add", path = "members", value = new[] { new { value = userName } } },
            },
        }));
        Assert.Equal(HttpStatusCode.OK, patchAdd.StatusCode);

        var store = _fixture.Services.GetRequiredService<IUserStore>();
        Assert.Contains(groupName, (await store.GetUserAsync(userName))!.Roles, StringComparer.OrdinalIgnoreCase);

        // PATCH remove member => role revoked.
        var patchRemove = await _client.PatchAsync($"/scim/v2/Groups/{groupId}", JsonContent.Create(new
        {
            Operations = new[]
            {
                new { op = "remove", path = "members", value = new[] { new { value = userName } } },
            },
        }));
        Assert.Equal(HttpStatusCode.OK, patchRemove.StatusCode);
        Assert.DoesNotContain(groupName, (await store.GetUserAsync(userName))!.Roles, StringComparer.OrdinalIgnoreCase);

        // PUT full replace members.
        var putResp = await _client.PutAsJsonAsync($"/scim/v2/Groups/{groupId}", new
        {
            displayName = groupName,
            members = new[] { new { value = userName } },
        });
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        Assert.Contains(groupName, (await store.GetUserAsync(userName))!.Roles, StringComparer.OrdinalIgnoreCase);

        // DELETE group => role revoked from all members.
        var deleteResp = await _client.DeleteAsync($"/scim/v2/Groups/{groupId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
        Assert.DoesNotContain(groupName, (await store.GetUserAsync(userName))!.Roles, StringComparer.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("PATCH /scim/v2/Groups/{id}")]
    public async Task PatchGroup_MemberValueShapes_AreAppliedOrRefused()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var userName = $"shape-user-{suffix}@example.com";
        await CreateUserAsync(userName);
        var created = await _client.PostAsJsonAsync("/scim/v2/Groups", new
        {
            displayName = $"shapes-{suffix}",
            members = new[] { new { value = userName } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var groupId = (await ReadAsync(created)).GetProperty("id").GetString()!;

        foreach (var unreadable in new object[] { 7, new { display = userName }, new object[] { new { value = userName }, new { value = 7 } } })
        {
            await AssertInvalidValueAsync(await PatchMembersAsync(groupId, "remove", unreadable));
            Assert.Equal([userName], await ReadMemberIdsAsync(groupId));
        }

        foreach (var single in new object[] { new { value = userName }, userName })
        {
            Assert.Equal(HttpStatusCode.OK, (await PatchMembersAsync(groupId, "remove", single)).StatusCode);
            Assert.Empty(await ReadMemberIdsAsync(groupId));
            Assert.Equal(HttpStatusCode.OK, (await PatchMembersAsync(groupId, "add", single)).StatusCode);
            Assert.Equal([userName], await ReadMemberIdsAsync(groupId));
        }

        Assert.Equal(HttpStatusCode.OK, (await PatchMembersAsync(groupId, "add", Array.Empty<object>())).StatusCode);
        Assert.Equal([userName], await ReadMemberIdsAsync(groupId));
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Groups")]
    [Endpoint("PUT /scim/v2/Groups/{id}")]
    public async Task GroupWrites_MemberWithoutAReadableValue_ReturnInvalidValueAndKeepTheMembers()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var userName = $"readable-user-{suffix}@example.com";
        var groupName = $"readable-{suffix}";
        await CreateUserAsync(userName);

        foreach (var unreadable in new object?[] { new { display = userName }, new { value = " " }, null })
        {
            await AssertInvalidValueAsync(await _client.PostAsJsonAsync("/scim/v2/Groups", GroupWith(unreadable)));
        }

        var created = await _client.PostAsJsonAsync("/scim/v2/Groups", GroupWith());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var groupId = (await ReadAsync(created)).GetProperty("id").GetString()!;

        foreach (var unreadable in new object?[] { new { display = userName }, new { value = " " }, null })
        {
            await AssertInvalidValueAsync(await _client.PutAsJsonAsync($"/scim/v2/Groups/{groupId}", GroupWith(unreadable)));
            Assert.Equal([userName], await ReadMemberIdsAsync(groupId));
        }

        object GroupWith(params object?[] others)
            => new { displayName = groupName, members = new object?[] { new { value = userName } }.Concat(others) };
    }

    private Task<HttpResponseMessage> PatchMembersAsync(string groupId, string op, object value)
        => _client.PatchAsync($"/scim/v2/Groups/{groupId}", JsonContent.Create(new
        {
            Operations = new[] { new { op, path = "members", value } },
        }));

    private async Task<string[]> ReadMemberIdsAsync(string groupId)
    {
        var group = await ReadAsync(await _client.GetAsync($"/scim/v2/Groups/{groupId}"));
        return group.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array
            ? [.. members.EnumerateArray().Select(member => member.GetProperty("value").GetString()!)]
            : [];
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ServiceProviderConfig")]
    public async Task ServiceProviderConfig_ReturnsSupportedFeatures()
    {
        var response = await _client.GetAsync("/scim/v2/ServiceProviderConfig");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var config = await ReadAsync(response);
        Assert.Contains(
            "urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig",
            config.GetProperty("schemas").EnumerateArray().Select(s => s.GetString()));
        Assert.True(config.GetProperty("patch").GetProperty("supported").GetBoolean());
        Assert.True(config.GetProperty("filter").GetProperty("supported").GetBoolean());

        var schemes = config.GetProperty("authenticationSchemes");
        Assert.Equal("oauthbearertoken", schemes[0].GetProperty("type").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ServiceProviderConfig")]
    [SecurityTest]
    public async Task ServiceProviderConfig_WithoutToken_ReturnsUnauthorized()
    {
        using var anon = _fixture.CreateClient();
        var response = await anon.GetAsync("/scim/v2/ServiceProviderConfig");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ResourceTypes")]
    public async Task ResourceTypes_ReturnsUserAndGroup()
    {
        var response = await _client.GetAsync("/scim/v2/ResourceTypes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.Equal(2, body.GetProperty("totalResults").GetInt32());
        var ids = body.GetProperty("Resources").EnumerateArray()
            .Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Contains("User", ids);
        Assert.Contains("Group", ids);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ResourceTypes/{id}")]
    public async Task ResourceType_ById_ReturnsUser()
    {
        var response = await _client.GetAsync("/scim/v2/ResourceTypes/User");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.Equal("User", body.GetProperty("id").GetString());
        Assert.Equal("/Users", body.GetProperty("endpoint").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ResourceTypes/{id}")]
    public async Task ResourceType_UnknownId_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/scim/v2/ResourceTypes/Nope");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Schemas")]
    public async Task Schemas_ReturnsUserAndGroupDefinitions()
    {
        var response = await _client.GetAsync("/scim/v2/Schemas");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.Equal(2, body.GetProperty("totalResults").GetInt32());
        var ids = body.GetProperty("Resources").EnumerateArray()
            .Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Contains("urn:ietf:params:scim:schemas:core:2.0:User", ids);
        Assert.Contains("urn:ietf:params:scim:schemas:core:2.0:Group", ids);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Schemas/{id}")]
    public async Task Schema_ById_ReturnsUserSchema()
    {
        var response = await _client.GetAsync("/scim/v2/Schemas/urn:ietf:params:scim:schemas:core:2.0:User");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.Equal("urn:ietf:params:scim:schemas:core:2.0:User", body.GetProperty("id").GetString());
        var attrNames = body.GetProperty("attributes").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Contains("userName", attrNames);
        Assert.Contains("active", attrNames);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    [SecurityTest]
    public async Task Request_WithoutBearerToken_ReturnsUnauthorized()
    {
        using var anon = _fixture.CreateClient();
        var response = await anon.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    [SecurityTest]
    public async Task Request_WithWrongBearerToken_ReturnsUnauthorized()
    {
        using var wrong = _fixture.CreateClient(c =>
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token"));
        var response = await wrong.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task CreateUserAsync(string userName)
    {
        var response = await _client.PostAsJsonAsync("/scim/v2/Users", new
        {
            userName,
            externalId = $"oidc|{userName}",
            displayName = userName,
            active = true,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task AssertInvalidValueAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ReadAsync(response);
        Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(text, _json);
    }
}
