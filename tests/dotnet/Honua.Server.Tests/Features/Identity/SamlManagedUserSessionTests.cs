// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.IdentityManagement)]
public sealed class SamlManagedUserSessionTests : IAsyncLifetime
{
    private const string ScimToken = "scim-integration-bearer-token-32-characters";

    private readonly X509Certificate2 _certificate = SamlTestAssertions.CreateSigningCertificate();
    private readonly WebAppFixture _fixture;
    private HttpClient _scim = null!;

    public SamlManagedUserSessionTests()
    {
        _fixture = SamlSignInTestFlow.CreateFixture(
            _certificate,
            new Dictionary<string, string>
            {
                ["Scim:BearerToken"] = ScimToken,
                ["Scim:OidcIssuer"] = "saml:" + SamlTestAssertions.Issuer,
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _scim = _fixture.CreateClient(client =>
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ScimToken));
    }

    public Task DisposeAsync()
    {
        _certificate.Dispose();
        return _fixture.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData("Operations")]
    [InlineData("operations")]
    [Endpoint("PATCH /scim/v2/Users/{id}")]
    [Endpoint("POST /saml/acs")]
    public async Task Deactivation_EndsTheSamlSessionAndRefusesLaterSignIns(string operationsName)
    {
        var nameId = Guid.NewGuid().ToString("N");
        var userName = $"{nameId}@example.com";
        await ProvisionAsync(userName, nameId);
        var session = await SignInAsync(nameId);
        Assert.True((await ReadSessionAsync(session)).IsAuthenticated);

        using var body = new StringContent(
            $$"""{"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"{{operationsName}}":[{"op":"replace","path":"active","value":false}]}""",
            Encoding.UTF8,
            "application/scim+json");
        using var deactivated = await _scim.PatchAsync($"/scim/v2/Users/{userName}", body);

        var user = await _fixture.Services.GetRequiredService<IUserStore>().GetUserAsync(userName);
        var outcome = new { Status = deactivated.StatusCode, UserIsActive = user!.IsActive, SessionIsOpen = (await ReadSessionAsync(session)).IsAuthenticated };
        Assert.Equal(new { Status = HttpStatusCode.OK, UserIsActive = false, SessionIsOpen = false }, outcome);
        Assert.False((await ReadSessionAsync(await SignInAsync(nameId))).IsAuthenticated);
    }

    [IntegrationTest]
    [Endpoint("PUT /scim/v2/Users/{id}")]
    [Endpoint("POST /saml/acs")]
    public async Task ReplaceUserWithoutActive_AfterDeactivation_KeepsUserInactiveAndRefusesSignIn()
    {
        var nameId = Guid.NewGuid().ToString("N");
        var userName = $"{nameId}@example.com";
        await ProvisionAsync(userName, nameId);
        Assert.True((await ReadSessionAsync(await SignInAsync(nameId))).IsAuthenticated);

        using var deactivateBody = new StringContent(
            """{"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{"op":"replace","path":"active","value":false}]}""",
            Encoding.UTF8,
            "application/scim+json");
        using var deactivated = await _scim.PatchAsync($"/scim/v2/Users/{userName}", deactivateBody);
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);

        using var replaceBody = new StringContent(
            $$"""{"userName":"{{userName}}","externalId":"{{nameId}}","displayName":"Renamed Inactive"}""",
            Encoding.UTF8,
            "application/scim+json");
        using var replaced = await _scim.PutAsync($"/scim/v2/Users/{userName}", replaceBody);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        using var replacedJson = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.False, replacedJson.RootElement.GetProperty("active").ValueKind);
        var user = await _fixture.Services.GetRequiredService<IUserStore>().GetUserAsync(userName);
        Assert.False(user!.IsActive);
        Assert.False((await ReadSessionAsync(await SignInAsync(nameId))).IsAuthenticated);
    }

    [IntegrationTest]
    [Endpoint("DELETE /scim/v2/Users/{id}")]
    [Endpoint("POST /saml/acs")]
    public async Task Deletion_EndsTheSamlSession()
    {
        const string nameId = "persistent-id-deleted";
        await ProvisionAsync("deleted@example.com", nameId);
        var session = await SignInAsync(nameId);
        Assert.True((await ReadSessionAsync(session)).IsAuthenticated);

        using var deleted = await _scim.DeleteAsync("/scim/v2/Users/deleted@example.com");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False((await ReadSessionAsync(session)).IsAuthenticated);
    }

    [IntegrationTest]
    [Endpoint("POST /saml/acs")]
    public async Task SignIn_TakesManagedRolesOnlyFromTheUserWithTheSameIssuerAndSubject()
    {
        await ProvisionAsync("roles@example.com", "persistent-id-roles");

        var matched = await ReadSessionAsync(await SignInAsync("persistent-id-roles"));
        var sameUserNameOnly = await ReadSessionAsync(await SignInAsync("ROLES@example.com"));

        Assert.True(matched.IsAuthenticated);
        Assert.True(sameUserNameOnly.IsAuthenticated);
        Assert.DoesNotContain("viewer", matched.Roles);
        Assert.Contains("viewer", sameUserNameOnly.Roles);
    }

    private async Task ProvisionAsync(string userName, string externalId)
    {
        using var created = await _scim.PostAsJsonAsync("/scim/v2/Users", new { userName, externalId, active = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    private async Task<string> SignInAsync(string nameId)
    {
        var samlResponse = SamlTestAssertions.CreateSignedResponse(
            _certificate, nameId, "person@example.com", "Person", ["viewer"]);
        using var response = await SamlSignInTestFlow.PostAcsAsync(_fixture, samlResponse, cookie: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return response.Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith(AdminAuthSessionStore.AuthSessionCookieName + "=", StringComparison.Ordinal))
            .Split(';')[0];
    }

    private async Task<SessionView> ReadSessionAsync(string sessionCookie)
    {
        using var client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("Cookie", sessionCookie));
        using var body = JsonDocument.Parse(await client.GetStringAsync("/api/v1/admin/auth/session"));
        var roles = body.RootElement.TryGetProperty("claims", out var claims) && claims.ValueKind == JsonValueKind.Array
            ? claims.EnumerateArray()
                .Where(static claim => claim.GetProperty("type").GetString() == System.Security.Claims.ClaimTypes.Role)
                .Select(static claim => claim.GetProperty("value").GetString()!)
                .ToArray()
            : [];
        return new SessionView
        {
            IsAuthenticated = body.RootElement.GetProperty("isAuthenticated").GetBoolean(),
            Roles = roles,
        };
    }

    private sealed record SessionView
    {
        public bool IsAuthenticated { get; init; }

        public string[] Roles { get; init; } = [];
    }
}
