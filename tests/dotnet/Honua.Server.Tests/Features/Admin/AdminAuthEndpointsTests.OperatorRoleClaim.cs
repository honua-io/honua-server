// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminAuthEndpointsTests
{
    private const string GroupsClaimType = "cognito:groups";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/api-keys")]
    public async Task CreateApiKey_WhenTheGroupsClaimIsTheRoleClaim_LetsAnAdminGroupMemberCreateAKey()
    {
        using var response = await CreateApiKeyAsAdminGroupMemberAsync(
            await _baseHost.GetRoleClaimHostAsync(GroupsClaimType));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/api-keys")]
    public async Task CreateApiKey_WhenTheGroupsClaimIsNotMapped_RefusesAndSaysWhatIsMissing()
    {
        using var response = await CreateApiKeyAsAdminGroupMemberAsync(
            await _baseHost.GetRoleClaimHostAsync("roles"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("detail").GetString().Should().Contain("full administrator access");
    }

    private static async Task<HttpResponseMessage> CreateApiKeyAsAdminGroupMemberAsync(SharedHostEntry host)
    {
        using var browser = host.CreateBrowser(client => client.BaseAddress = new Uri("https://localhost"));
        host.Stub!.RoleClaimType = GroupsClaimType;
        using var signedIn = await ExchangeDefaultGenericOidcTokenAsync(browser, host.Stub);
        signedIn.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await BrowserCsrf.SetHeaderAsync(browser);

        return await browser.PostAsJsonAsync("/api/v1/admin/api-keys", new { name = "first key", permissions = new[] { "admin" } });
    }
}
