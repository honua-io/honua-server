// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Sharing;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class SharingOAuth2RegisteredClientTests : IAsyncLifetime
{
    private const string AdminPassword = WebAppFixture.SharedAdminPassword;
    private const string DeploymentAllowedOrigin = "https://app.example.com/";
    private const string RegisteredRedirect = "https://app.example.com/oauth/redirect";
    private const string SameOriginOtherPath = "https://app.example.com/oauth/other";
    private const string OutsideDeploymentRedirect = "https://other.example.com/oauth/redirect";
    private const string Verifier = "registered-client-pkce-verifier-0123456789-abcdefghijklmnop";

    private readonly WebAppFixture _fixture;

    public SharingOAuth2RegisteredClientTests()
    {
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("Authentication:PortalToken:RequireHttps", "false");
                builder.UseSetting("Authentication:PortalToken:OAuth2:AllowedRedirectUris:0", DeploymentAllowedOrigin);
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", SharingOAuth2CallbackE2ETests.IdpAuthority);
                builder.UseSetting("Oidc:Generic:ClientId", SharingOAuth2CallbackE2ETests.IdpClientId);
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SharingOAuth2CallbackE2ETests.IdpSigningKey);
            })
            .ConfigureServices(services =>
            {
                services.AddHttpClient(PortalOAuthBroker.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(SharingOAuth2CallbackE2ETests.CreateMockOidcHandler);
            });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    [Endpoint("POST /sharing/rest/oauth2/token")]
    public async Task NamedUserFlow_RegisteredClient_RoundTripsAndRefusesAfterDeletion()
    {
        var store = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var created = await CreatePublicClientAsync(store, "registered-spa", ["authorization_code", "refresh_token"]);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var state = await BeginAuthorizeAsync(client, created.Record.ClientId, RegisteredRedirect);
        var code = await CompleteCallbackAsync(client, state, RegisteredRedirect);

        using var exchange = await ExchangeCodeAsync(client, created.Record.ClientId, code);
        exchange.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstRefresh = await ReadPropertyAsync(exchange, "refresh_token");
        firstRefresh.Should().NotBeNullOrWhiteSpace();

        using var refresh = await RefreshAsync(client, created.Record.ClientId, firstRefresh!);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
        var rotatedRefresh = await ReadPropertyAsync(refresh, "refresh_token");
        rotatedRefresh.Should().NotBeNullOrWhiteSpace();

        await store.DeleteAsync(created.Record.Id, CancellationToken.None);
        using var afterDelete = await RefreshAsync(client, created.Record.ClientId, rotatedRefresh!);
        afterDelete.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadPropertyAsync(afterDelete, "error")).Should().Be("invalid_client");
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_RegisteredClient_EnforcesExactRedirectUriInAdditionToDeploymentAllowList()
    {
        var store = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var created = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "strict-redirect-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code"],
                RedirectUris: [RegisteredRedirect, OutsideDeploymentRedirect],
                AllowedScopes: [],
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);

        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        // Same deployment-allowed origin, but not exact-matched in client.RedirectUris -> direct 400.
        using var wrongPath = await client.GetAsync(BuildAuthorizeUrl(created.Record.ClientId, SameOriginOtherPath));
        await wrongPath.AssertGeoServicesErrorAsync(400);
        wrongPath.Headers.Location.Should().BeNull();

        // Listed on the client, but not in deployment allow-list -> direct 400.
        using var outsideDeployment = await client.GetAsync(BuildAuthorizeUrl(created.Record.ClientId, OutsideDeploymentRedirect));
        await outsideDeployment.AssertGeoServicesErrorAsync(400);
        outsideDeployment.Headers.Location.Should().BeNull();

        // Unregistered app id keeps deployment allow-list behaviour on the same host.
        using var unregistered = await client.GetAsync(BuildAuthorizeUrl("arcgispro", SameOriginOtherPath));
        unregistered.StatusCode.Should().Be(HttpStatusCode.Redirect);
        unregistered.Headers.Location!.AbsoluteUri.Should().StartWith($"{SharingOAuth2CallbackE2ETests.IdpAuthority}/authorize");
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_RegisteredClientDisallowedGrantOrExpired_IsRefused()
    {
        var store = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var m2mOnly = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "m2m-with-redirect",
                ClientType: OAuthClientType.Confidential,
                AllowedGrantTypes: ["client_credentials"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);
        var expired = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "expired-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedBy: "test"),
            CancellationToken.None);

        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        using var grantDenied = await client.GetAsync(BuildAuthorizeUrl(m2mOnly.Record.ClientId, RegisteredRedirect));
        grantDenied.StatusCode.Should().Be(HttpStatusCode.Redirect);
        grantDenied.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(RegisteredRedirect);
        QueryHelpers.ParseQuery(grantDenied.Headers.Location.Query)["error"].ToString().Should().Be("unauthorized_client");

        using var expiredResponse = await client.GetAsync(BuildAuthorizeUrl(expired.Record.ClientId, RegisteredRedirect));
        await expiredResponse.AssertGeoServicesErrorAsync(400);
        expiredResponse.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_RegisteredClientDeletedMidFlow_IsRefused()
    {
        var store = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var created = await CreatePublicClientAsync(store, "deleted-before-callback", ["authorization_code"]);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        var callbackState = await BeginAuthorizeAsync(client, created.Record.ClientId, RegisteredRedirect);
        await store.DeleteAsync(created.Record.Id, CancellationToken.None);

        using var callbackDenied = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = callbackState, ["code"] = "mock-idp-code" }));
        await callbackDenied.AssertGeoServicesErrorAsync(400);
        callbackDenied.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /sharing/rest/oauth2/token")]
    public async Task Exchange_RegisteredClientDeletedBeforeRedemption_IsRefused()
    {
        var store = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var created = await CreatePublicClientAsync(store, "deleted-before-exchange", ["authorization_code"]);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        var exchangeState = await BeginAuthorizeAsync(client, created.Record.ClientId, RegisteredRedirect);
        var code = await CompleteCallbackAsync(client, exchangeState, RegisteredRedirect);
        await store.DeleteAsync(created.Record.Id, CancellationToken.None);

        using var exchangeDenied = await ExchangeCodeAsync(client, created.Record.ClientId, code);
        exchangeDenied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadPropertyAsync(exchangeDenied, "error")).Should().Be("invalid_client");
    }

    private static Task<OAuthClientCreateResult> CreatePublicClientAsync(
        IOAuthClientStore store,
        string name,
        IReadOnlyList<string> grantTypes)
        => store.CreateAsync(
            new OAuthClientRegistration(
                Name: name,
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: grantTypes,
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);

    private static Task<HttpResponseMessage> ExchangeCodeAsync(HttpClient client, string clientId, string code)
        => PostFormAsync(
            client,
            ("grant_type", "authorization_code"),
            ("code", code),
            ("redirect_uri", RegisteredRedirect),
            ("client_id", clientId),
            ("code_verifier", Verifier));

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string clientId, string refreshToken)
        => PostFormAsync(
            client,
            ("grant_type", "refresh_token"),
            ("refresh_token", refreshToken),
            ("client_id", clientId));

    private static string BuildAuthorizeUrl(string clientId, string redirectUri)
    {
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
        return QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["state"] = "client-state",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        });
    }

    private static async Task<string> BeginAuthorizeAsync(HttpClient client, string clientId, string redirectUri)
    {
        using var response = await client.GetAsync(BuildAuthorizeUrl(clientId, redirectUri));
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.AbsoluteUri.Should().StartWith($"{SharingOAuth2CallbackE2ETests.IdpAuthority}/authorize");
        return QueryHelpers.ParseQuery(response.Headers.Location.Query)["state"].ToString();
    }

    private static async Task<string> CompleteCallbackAsync(HttpClient client, string state, string expectedRedirect)
    {
        using var response = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = state, ["code"] = "mock-idp-code" }));
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(expectedRedirect);
        return QueryHelpers.ParseQuery(response.Headers.Location.Query)["code"].ToString();
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client,
        params (string Key, string Value)[] fields)
    {
        var pairs = fields.Select(static pair => new KeyValuePair<string, string>(pair.Key, pair.Value));
        using var content = new FormUrlEncodedContent(pairs);
        return await client.PostAsync("/sharing/rest/oauth2/token", content);
    }

    private static async Task<string?> ReadPropertyAsync(HttpResponseMessage response, string property)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty(property, out var value) ? value.GetString() : null;
    }
}
