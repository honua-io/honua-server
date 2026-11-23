// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Studio.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Studio;

// GET /api/v1/studio/session is the Console's Studio bootstrap. The principal id it returns is
// the owner Studio records on the caller's drafts, so the Console's "my drafts" view depends on
// the two staying the same value.
public sealed partial class StudioPackageEndpointsTests
{
    private const string SessionRoute = "/api/v1/studio/session";

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/session")]
    [Endpoint("POST /api/v1/studio/package-drafts")]
    public async Task StudioSession_EndUserCallers_PrincipalIdIsTheOwnerOfTheirDrafts()
    {
        await using var endUserFixture = await CreateEndUserFixtureAsync();
        var apiKeyStore = endUserFixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var aliceKey = await apiKeyStore.CreateAsync("alice", ["studio:enduser"], null, null, CancellationToken.None);
        var bobKey = await apiKeyStore.CreateAsync("bob", ["studio:enduser"], null, null, CancellationToken.None);
        using var aliceClient = endUserFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", aliceKey.Key));
        using var bobClient = endUserFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", bobKey.Key));

        var aliceSession = await ReadSessionAsync(aliceClient);
        var bobSession = await ReadSessionAsync(bobClient);

        aliceSession.PrincipalId.Should().NotBe(bobSession.PrincipalId);
        aliceSession.EnvironmentId.Should().Be("default");

        using var createResponse = await aliceClient.PostAsync(
            "/api/v1/studio/package-drafts",
            JsonContent(
                new CreateStudioPackageDraftRequest
                {
                    PackageKey = $"session-owner-{Guid.NewGuid():N}",
                    WorkspaceId = "studio",
                    Envelope = BuildEnvelope("1=1"),
                },
                StudioApiJsonContext.Default.CreateStudioPackageDraftRequest));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var draft = await ReadAsync(createResponse, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);

        draft.OwnerId.Should().Be(aliceSession.PrincipalId);
    }

    // With end-user Studio authorization off (the default) the session route is admin-only, like
    // the lifecycle routes the Console calls next.
    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/session")]
    public async Task StudioSession_FlagOff_NonAdminScopedKeyIsForbidden()
    {
        var apiKeyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var scopedKey = await apiKeyStore.CreateAsync(
            $"session-scoped-{Guid.NewGuid():N}", ["studio:enduser"], null, null, CancellationToken.None);
        using var scopedClient = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", scopedKey.Key));

        using var scoped = await scopedClient.GetAsync(SessionRoute);
        using var admin = await _client.GetAsync(SessionRoute);

        scoped.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        admin.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // A bad environment id or path base must fail closed with a non-cacheable 503 that names the
    // settings, never a bootstrap the Console would bind to the wrong environment or origin.
    [IntegrationTheory]
    [Endpoint("GET /api/v1/studio/session")]
    [InlineData("Studio:Session:EnvironmentId", "not a valid id")]
    [InlineData("Studio:Session:SourcePathBase", "//evil.example/api")]
    [InlineData("Studio:Session:SourcePathBase", "/api?redirect=x")]
    public async Task StudioSession_Misconfigured_Returns503ProblemThatIsNotCached(string key, string value)
    {
        await using var fixture = new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting(key, value);
        });
        await fixture.InitializeAsync();
        using var adminClient = fixture.CreateAdminClient();

        using var response = await adminClient.GetAsync(SessionRoute);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(key).And.NotContain(value);
    }

    private static async Task<StudioSessionBootstrap> ReadSessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync(SessionRoute);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        return await ReadAsync(response, StudioApiJsonContext.Default.ApiResponseStudioSessionBootstrap);
    }
}
