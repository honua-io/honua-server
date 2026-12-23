// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.Admin;
using Honua.Server.Tests.Features.Identity;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.StagedUploads;

// A signed-in person whose account changes while an upload is open.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadManagedUserTests : IAsyncLifetime
{
    private const string AdminPassword = "staged-upload-managed-user-key";
    private const string ScimToken = "scim-integration-bearer-token-32-characters";
    private static readonly byte[] _content = "abcdefgh"u8.ToArray();
    private readonly X509Certificate2 _certificate = SamlTestAssertions.CreateSigningCertificate();
    private readonly WebAppFixture _fixture;

    public StagedUploadManagedUserTests() => _fixture = SamlSignInTestFlow.CreateFixture(_certificate, new Dictionary<string, string>
    {
        ["HONUA_ADMIN_PASSWORD"] = AdminPassword,
        ["Scim:BearerToken"] = ScimToken,
        ["Scim:OidcIssuer"] = "saml:" + SamlTestAssertions.Issuer,
        ["StagedUploads:PartBytes"] = "4",
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync()
    {
        _certificate.Dispose();
        return _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task EveryRoute_AfterTheUserLosesTheAdminRole_IsForbiddenUntilItIsGivenBack()
    {
        const string user = "demoted@example.com";
        using var uploader = await SignInAsAdminAsync(user);
        var id = await BeginWithFirstPartAsync(uploader);

        await SetRolesAsync(user, []);
        (await uploader.GetAsync(id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await ShouldRefuseEveryWriteAsync(uploader, id, HttpStatusCode.Forbidden);

        await SetRolesAsync(user, ["admin"]);
        await ShouldStillHoldOnlyTheFirstPartAsync(uploader, id);
        await ShouldSucceedAsync(await uploader.PutPartAsync(id, 2, _content[4..]));
        (await uploader.CompleteSessionAsync(id)).SizeBytes.Should().Be(_content.Length);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task EveryRoute_AfterTheUserIsDeactivated_IsRefusedUntilTheyReturn()
    {
        const string user = "deactivated-uploader@example.com";
        using var uploader = await SignInAsAdminAsync(user);
        var id = await BeginWithFirstPartAsync(uploader);

        await PatchUserAsync(user, new { op = "replace", path = "active", value = false });
        (await uploader.GetAsync(id)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The browser's request token belonged to the signed-in user, so a write is refused before its session is read.
        await ShouldRefuseEveryWriteAsync(uploader, id, HttpStatusCode.BadRequest);

        await PatchUserAsync(user, new { op = "replace", path = "active", value = true });
        await SetRolesAsync(user, ["admin"]);
        using var returned = await SignInAsync(user);
        await ShouldStillHoldOnlyTheFirstPartAsync(returned, id);
    }

    private static async Task<Guid> BeginWithFirstPartAsync(UploadSessionClient uploader)
    {
        var id = (await uploader.CreateSessionAsync(_content)).SessionId;
        await ShouldSucceedAsync(await uploader.PutPartAsync(id, 1, _content[..4]));
        return id;
    }

    private static async Task ShouldRefuseEveryWriteAsync(UploadSessionClient uploader, Guid id, HttpStatusCode status)
    {
        (await uploader.CreateAsync(Describe(_content), "refused")).StatusCode.Should().Be(status);
        (await uploader.PutPartAsync(id, 2, _content[4..])).StatusCode.Should().Be(status);
        (await uploader.CompleteAsync(id)).StatusCode.Should().Be(status);
        (await uploader.AbortAsync(id)).StatusCode.Should().Be(status);
    }

    private static async Task ShouldStillHoldOnlyTheFirstPartAsync(UploadSessionClient uploader, Guid id)
    {
        var session = await uploader.GetSessionAsync(id);
        session.State.Should().Be("uploading");
        session.AcknowledgedParts.Should().Equal(1);
    }

    private async Task<UploadSessionClient> SignInAsAdminAsync(string user)
    {
        using var scim = CreateScimClient();
        await ShouldSucceedAsync(await scim.PostAsJsonAsync("/scim/v2/Users", new { userName = user, externalId = user, active = true }));
        await SetRolesAsync(user, ["admin"]);
        return await SignInAsync(user);
    }

    private async Task<UploadSessionClient> SignInAsync(string user)
    {
        var assertion = SamlTestAssertions.CreateSignedResponse(_certificate, user, user, "Uploader", ["viewer"]);
        using var response = await SamlSignInTestFlow.PostAcsAsync(_fixture, assertion, cookie: null);
        await ShouldSucceedAsync(response);
        var session = response.Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith(AdminAuthSessionStore.AuthSessionCookieName + "=", StringComparison.Ordinal))
            .Split(';')[0];
        var browser = _fixture.CreateClient(http =>
        {
            http.BaseAddress = new Uri("https://localhost");
            http.DefaultRequestHeaders.Add("Cookie", session);
        });
        await BrowserCsrf.SetHeaderAsync(browser);
        return new UploadSessionClient(browser);
    }

    private async Task SetRolesAsync(string user, IReadOnlyList<string> roles)
    {
        using var admin = _fixture.CreateClient(http => http.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        await ShouldSucceedAsync(await admin.PutAsJsonAsync($"/api/v1/admin/users/{user}/roles", new UpdateUserRolesRequest { Roles = roles }));
    }

    private async Task PatchUserAsync(string user, object operation)
    {
        using var scim = CreateScimClient();
        await ShouldSucceedAsync(await scim.PatchAsync($"/scim/v2/Users/{user}", JsonContent.Create(new { Operations = new[] { operation } })));
    }

    private HttpClient CreateScimClient()
        => _fixture.CreateClient(http => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ScimToken));
}
