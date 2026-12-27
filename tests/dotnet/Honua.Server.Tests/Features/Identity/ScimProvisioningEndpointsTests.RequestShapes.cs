// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Identity;

// Bodies are raw JSON text: a serializer would change the letter case of the names under test.
public partial class ScimProvisioningEndpointsTests
{
    [IntegrationTheory]
    [Endpoint("PATCH /scim/v2/Users/{id}")]
    [InlineData("""{"op":"Replace","path":"active","value":"False"}""")]
    [InlineData("""{"op":"replace","path":"active","value":false}""")]
    [InlineData("""{"op":"replace","value":{"active":false}}""")]
    [InlineData("""{"OP":"REPLACE","Value":{"Active":"false"}}""")]
    [InlineData("""{"op":"replace","path":"urn:ietf:params:scim:schemas:core:2.0:User:active","value":false}""")]
    public async Task PatchUser_ActiveFalse_DeactivatesTheUser(string operation)
    {
        var userName = $"shape-{Guid.NewGuid():N}@example.com";
        await CreateUserAsync(userName);

        using var response = await PatchRawAsync($"/scim/v2/Users/{userName}", operation);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.False((await ReadAsync(response)).GetProperty("active").GetBoolean());
        Assert.False((await StoredUserAsync(userName)).IsActive);
    }

    [IntegrationTheory]
    [Endpoint("PATCH /scim/v2/Groups/{id}")]
    [InlineData("""{"op":"Add","path":"members","value":[{"$ref":null,"value":"USER"}]}""", """{"op":"Remove","path":"members","value":[{"$ref":null,"value":"USER"}]}""")]
    [InlineData("""{"op":"add","path":"members","value":[{"value":"USER","display":"USER"}]}""", """{"op":"remove","path":"members","value":[{"value":"USER"}]}""")]
    [InlineData("""{"Op":"ADD","Path":"Members","Value":[{"Value":"USER"}]}""", """{"Op":"REMOVE","Path":"Members","Value":[{"Value":"USER"}]}""")]
    [InlineData("""{"op":"add","path":"urn:ietf:params:scim:schemas:core:2.0:Group:members","value":[{"value":"USER"}]}""", """{"op":"remove","path":"urn:ietf:params:scim:schemas:core:2.0:Group:members","value":[{"value":"USER"}]}""")]
    public async Task PatchGroup_AddThenRemoveMember_ChangesOnlyThatMemberAndTheRole(string add, string remove)
    {
        var suffix = Guid.NewGuid().ToString("N");
        string userName = $"shape-{suffix}@example.com", other = $"other-{suffix}@example.com", groupName = $"shapes-{suffix}";
        await CreateUserAsync(userName);
        await CreateUserAsync(other);
        using var created = await SendRawAsync(HttpMethod.Post, "/scim/v2/Groups", $$"""{"displayName":"{{groupName}}","members":[{"value":"{{other}}"}]}""");
        var groupId = (await ReadAsync(created)).GetProperty("id").GetString()!;

        await PatchToAsync(add, [other, userName]);
        await PatchToAsync(remove, [other]);

        async Task PatchToAsync(string operation, string[] members)
        {
            using var response = await PatchRawAsync($"/scim/v2/Groups/{groupId}", operation.Replace("USER", userName, StringComparison.Ordinal));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal(members, (await ReadMemberIdsAsync(groupId)).Order());
            Assert.Equal(members.Contains(userName), (await StoredUserAsync(userName)).Roles.Contains(groupName));
            Assert.Contains(groupName, (await StoredUserAsync(other)).Roles);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /scim/v2/Users")]
    public async Task CreateUser_AttributeNamesInAnotherCase_StoresEveryAttribute()
    {
        var userName = $"names-{Guid.NewGuid():N}@example.com";

        using var response = await SendRawAsync(
            HttpMethod.Post,
            "/scim/v2/Users",
            $$"""{"UserName":"{{userName}}","EXTERNALID":"oidc|{{userName}}","DisplayName":"Names","Active":"False","Emails":[{"Value":"{{userName}}","Primary":true}]}""");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var stored = await StoredUserAsync(userName);
        Assert.Equal($"oidc|{userName}", stored.ExternalId);
        Assert.Equal("Names", stored.DisplayName);
        Assert.Equal(userName, stored.Email);
        Assert.False(stored.IsActive);
    }

    [IntegrationTheory]
    [Endpoint("POST /scim/v2/Users")]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    [InlineData("\"no\"")]
    [InlineData("null")]
    [InlineData("0")]
    public async Task UserWrite_ActiveIsNotABoolean_IsRefusedAndNamesTheAttribute(string active)
    {
        var suffix = Guid.NewGuid().ToString("N");
        string newUser = $"new-{suffix}@example.com", existing = $"existing-{suffix}@example.com";
        await CreateUserAsync(existing);

        await AssertRefusedAsync(HttpMethod.Post, "/scim/v2/Users", newUser);
        await AssertRefusedAsync(HttpMethod.Put, $"/scim/v2/Users/{existing}", existing);

        Assert.Null(await _fixture.Services.GetRequiredService<IUserStore>().GetUserAsync(newUser));
        Assert.True((await StoredUserAsync(existing)).IsActive);

        async Task AssertRefusedAsync(HttpMethod method, string resource, string userName)
        {
            using var response = await SendRawAsync(
                method, resource, $$"""{"userName":"{{userName}}","externalId":"oidc|{{userName}}","active":{{active}}}""");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await ReadAsync(response);
            Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
            Assert.Contains("active", error.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_ActiveAsText_DeactivatesTheUser()
    {
        var userName = $"replace-{Guid.NewGuid():N}@example.com";
        await CreateUserAsync(userName);

        using var response = await SendRawAsync(
            HttpMethod.Put, $"/scim/v2/Users/{userName}", $$"""{"userName":"{{userName}}","externalId":"oidc|{{userName}}","active":"False"}""");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.False, (await ReadAsync(response)).GetProperty("active").ValueKind);
        Assert.False((await StoredUserAsync(userName)).IsActive);
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    public async Task ReplaceUser_WithoutActive_PreservesStoredActiveState()
    {
        var userName = $"preserve-active-{Guid.NewGuid():N}@example.com";
        await CreateUserAsync(userName);

        using var activeUpdate = await SendRawAsync(
            HttpMethod.Put,
            $"/scim/v2/Users/{userName}",
            $$"""{"userName":"{{userName}}","externalId":"oidc|{{userName}}","displayName":"Still Active"}""");
        Assert.Equal(HttpStatusCode.OK, activeUpdate.StatusCode);
        Assert.True((await ReadAsync(activeUpdate)).GetProperty("active").GetBoolean());
        Assert.True((await StoredUserAsync(userName)).IsActive);

        using var deactivated = await PatchRawAsync(
            $"/scim/v2/Users/{userName}",
            """{"op":"replace","path":"active","value":false}""");
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        Assert.False((await StoredUserAsync(userName)).IsActive);

        using var inactiveUpdate = await SendRawAsync(
            HttpMethod.Put,
            $"/scim/v2/Users/{userName}",
            $$"""{"userName":"{{userName}}","externalId":"oidc|{{userName}}","displayName":"Still Inactive"}""");
        Assert.Equal(HttpStatusCode.OK, inactiveUpdate.StatusCode);
        var updated = await ReadAsync(inactiveUpdate);
        Assert.Equal(JsonValueKind.False, updated.GetProperty("active").ValueKind);
        Assert.Equal("Still Inactive", updated.GetProperty("displayName").GetString());
        Assert.False((await StoredUserAsync(userName)).IsActive);
    }

    [IntegrationTheory]
    [Endpoint("POST /scim/v2/Users")]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    [InlineData("[null]")]
    [InlineData("[null,{\"value\":\"valid@example.com\"}]")]
    [InlineData("[{\"value\":\"valid@example.com\"},null]")]
    public async Task UserWrite_NullEmailEntry_ReturnsInvalidValue(string emailsJson)
    {
        var suffix = Guid.NewGuid().ToString("N");
        string newUser = $"null-email-new-{suffix}@example.com", existing = $"null-email-existing-{suffix}@example.com";
        await CreateUserAsync(existing);

        using var create = await SendRawAsync(
            HttpMethod.Post,
            "/scim/v2/Users",
            $$"""{"userName":"{{newUser}}","externalId":"oidc|{{newUser}}","emails":{{emailsJson}}}""");
        await AssertInvalidValueAsync(create);
        Assert.Null(await _fixture.Services.GetRequiredService<IUserStore>().GetUserAsync(newUser));

        using var replace = await SendRawAsync(
            HttpMethod.Put,
            $"/scim/v2/Users/{existing}",
            $$"""{"userName":"{{existing}}","externalId":"oidc|{{existing}}","emails":{{emailsJson}}}""");
        await AssertInvalidValueAsync(replace);
    }

    [IntegrationTest]
    [Endpoint("PATCH /scim/v2/Users/{id}")]
    [Endpoint("PATCH /scim/v2/Groups/{id}")]
    public async Task Patch_NullOperationEntry_ReturnsInvalidValue()
    {
        var suffix = Guid.NewGuid().ToString("N");
        string userName = $"null-op-{suffix}@example.com", groupName = $"null-op-{suffix}";
        await CreateUserAsync(userName);
        using var created = await SendRawAsync(
            HttpMethod.Post,
            "/scim/v2/Groups",
            $$"""{"displayName":"{{groupName}}","members":[{"value":"{{userName}}"}]}""");
        var groupId = (await ReadAsync(created)).GetProperty("id").GetString()!;

        using var userPatch = await PatchRawAsync($"/scim/v2/Users/{userName}", "null");
        await AssertInvalidValueAsync(userPatch);
        Assert.True((await StoredUserAsync(userName)).IsActive);

        using var groupPatch = await PatchRawAsync($"/scim/v2/Groups/{groupId}", "null");
        await AssertInvalidValueAsync(groupPatch);
        Assert.Equal([userName], await ReadMemberIdsAsync(groupId));
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    [Endpoint("GET /scim/v2/Groups")]
    public async Task Lookup_BeforeAndAfterCreate_AnswersWithTheStandardListNames()
    {
        var name = $"lookup-{Guid.NewGuid():N}@example.com";
        var users = $"/scim/v2/Users?filter=userName%20eq%20%22{name}%22&startIndex=1&count=100";
        var groups = $"/scim/v2/Groups?excludedAttributes=members&filter=displayName%20eq%20%22{name}%22";
        Assert.Empty(await ListAsync(users));
        Assert.Empty(await ListAsync(groups));

        await CreateUserAsync(name);
        using var created = await SendRawAsync(HttpMethod.Post, "/scim/v2/Groups", $$"""{"displayName":"{{name}}"}""");

        Assert.Equal(name, Assert.Single(await ListAsync(users)).GetProperty("userName").GetString());
        Assert.Equal(name, Assert.Single(await ListAsync(groups)).GetProperty("displayName").GetString());

        async Task<JsonElement[]> ListAsync(string url)
        {
            var body = await ReadAsync(await _client.GetAsync(url));
            Assert.Equal(
                ["Resources", "itemsPerPage", "schemas", "startIndex", "totalResults"],
                body.EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal));
            var resources = body.GetProperty("Resources").EnumerateArray().ToArray();
            Assert.Equal(resources.Length, body.GetProperty("totalResults").GetInt32());
            return resources;
        }
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Schemas/{id}")]
    public async Task Schema_ById_NamesItsOwnSchema()
    {
        var body = await ReadAsync(await _client.GetAsync("/scim/v2/Schemas/urn:ietf:params:scim:schemas:core:2.0:Group"));

        Assert.True(body.TryGetProperty("schemas", out var schemas), body.GetRawText());
        Assert.Equal("urn:ietf:params:scim:schemas:core:2.0:Schema", Assert.Single(schemas.EnumerateArray()).GetString());
    }

    private async Task<ManagedUser> StoredUserAsync(string userName)
        => (await _fixture.Services.GetRequiredService<IUserStore>().GetUserAsync(userName))!;

    private Task<HttpResponseMessage> PatchRawAsync(string resource, string operation)
        => SendRawAsync(
            HttpMethod.Patch,
            resource,
            $$"""{"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{{operation}}]}""");

    private Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string resource, string json)
        => _client.SendAsync(new HttpRequestMessage(method, resource)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/scim+json"),
        });
}
