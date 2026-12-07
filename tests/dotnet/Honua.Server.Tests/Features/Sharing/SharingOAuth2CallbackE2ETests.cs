// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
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
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.Sharing;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class SharingOAuth2CallbackE2ETests : IAsyncLifetime
{
    private const string AdminPassword = WebAppFixture.SharedAdminPassword;
    private const string ClientId = "arcgispro";
    private const string RedirectUri = "https://app.example.com/oauth/redirect";
    private const string OtherAllowedRedirectUri = "https://app.example.com/oauth/other";

    // Mock IdP coordinates. The broker derives the discovery URL from the provider
    // Authority; the stub serves discovery + token regardless of host.
    private const string IdpAuthority = "https://oidc.test";
    private const string IdpClientId = "honua-confidential-client";
    private const string IdpSigningKey = "OidcCallbackE2ESymmetricSigningKey-0123456789-abcdef";

    private readonly WebAppFixture _fixture;

    public SharingOAuth2CallbackE2ETests()
    {
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("Authentication:PortalToken:RequireHttps", "false");

                // Allow-list the ArcGIS client redirect (open-redirect mitigation).
                builder.UseSetting("Authentication:PortalToken:OAuth2:AllowedRedirectUris:0", RedirectUri);
                builder.UseSetting("Authentication:PortalToken:OAuth2:AllowedRedirectUris:1", OtherAllowedRedirectUri);

                // UseOidc stays false. The bridge callback must validate the IdP token
                // itself whenever OIDC is configured.

                // A Generic OIDC provider with a static symmetric signing key: the
                // verifier validates the id_token without JWKS discovery, and the
                // broker treats Authority as the discovery base for the mock IdP.
                builder.UseSetting("Oidc:Enabled", "true");
                // RequireHttps stays true (the options validator enforces it); the
                // mock IdP authority is https and the broker's HTTP calls are served
                // by the in-process MockOidcProviderHandler, so no real TLS is needed.
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", IdpAuthority);
                builder.UseSetting("Oidc:Generic:ClientId", IdpClientId);
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", IdpSigningKey);
            })
            .ConfigureServices(services =>
            {
                // Intercept the broker's discovery/token HTTP calls with a mock IdP.
                services.AddHttpClient(PortalOAuthBroker.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new MockOidcProviderHandler());
            });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("client-state-xyz", "callback-e2e-pkce-verifier-value-abcdefghijklmnopqrstuvwx")]
    [InlineData("client--state_xyz", "callback--e2e-pkce-verifier-value-abcdefghijklmnopqrstuvwx-193")]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_FullIdpRoundTrip_IssuesGeoServicesCodeAndMintsToken(string clientState, string verifier)
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        // 1. authorize: creates a broker session and redirects to the (mock) IdP
        //    authorize endpoint carrying the combined state.
        var challenge = WebEncoders.Base64UrlEncode(
            System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        if (verifier.Contains("--", StringComparison.Ordinal))
        {
            challenge.Should().Contain("--", "this deterministic vector covers opaque query and form PKCE values");
        }

        var authorizeUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = clientState,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        });

        using var authorizeResponse = await client.GetAsync(authorizeUrl);
        authorizeResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var idpRedirect = authorizeResponse.Headers.Location;
        idpRedirect.Should().NotBeNull();
        idpRedirect!.AbsoluteUri.Should().StartWith($"{IdpAuthority}/authorize");

        var idpQuery = QueryHelpers.ParseQuery(idpRedirect.Query);
        var combinedState = idpQuery["state"].ToString();
        combinedState.Should().NotBeNullOrWhiteSpace();
        combinedState.Should().MatchRegex("^[0-9a-f]{64}\\.[0-9a-f]{64}$",
            "both generated values retain the reviewed 256-bit hexadecimal representation");
        var idpNonce = idpQuery["nonce"].ToString();
        idpNonce.Should().MatchRegex("^[0-9a-f]{64}$",
            "the broker sends a 256-bit hexadecimal nonce to bind the returned ID token");

        // 2. callback: the mock IdP returns to Honua with a code + the combined state.
        //    The broker exchanges the IdP code (stub returns a signed id_token),
        //    verifies the principal and nonce, and redirects to the allow-listed ArcGIS
        //    redirect_uri with a Honua-minted authorization code.
        var callbackUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/callback", new Dictionary<string, string?>
        {
            ["state"] = combinedState,
            ["code"] = $"mock-idp-authorization-code:{idpNonce}",
        });

        using var callbackResponse = await client.GetAsync(callbackUrl);
        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var clientRedirect = callbackResponse.Headers.Location;
        clientRedirect.Should().NotBeNull();
        clientRedirect!.GetLeftPart(UriPartial.Path).Should().Be(RedirectUri);

        var clientQuery = QueryHelpers.ParseQuery(clientRedirect.Query);
        clientQuery["state"].ToString().Should().Be(clientState);
        var arcgisCode = clientQuery["code"].ToString();
        arcgisCode.Should().NotBeNullOrWhiteSpace();

        // 3. token: exchange the Honua authorization code (with PKCE) for an access token.
        using var tokenRequestContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", arcgisCode),
            new KeyValuePair<string, string>("redirect_uri", RedirectUri),
            new KeyValuePair<string, string>("client_id", ClientId),
            new KeyValuePair<string, string>("code_verifier", verifier),
        });
        using var tokenResponse = await client.PostAsync(
            "/sharing/rest/oauth2/token",
            tokenRequestContent);

        tokenResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await tokenResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("access_token").GetString().Should().NotBeNullOrWhiteSpace();
        doc.RootElement.GetProperty("expires_in").GetInt64().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_NonAllowListedRedirectUri_RejectsWithoutRedirect()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var url = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = "https://evil.example.com/steal",
            ["state"] = "client-state-xyz",
            ["code_challenge"] = "abc",
            ["code_challenge_method"] = "S256",
        });

        using var response = await client.GetAsync(url);

        // Open-redirect mitigation: a non-allow-listed redirect_uri is a direct 400
        // and is NEVER redirected to.
        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_RegisteredClient_RefusesARedirectOutsideItsRegistration()
    {
        var clients = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var registered = await clients.CreateAsync(
            new OAuthClientRegistration("Field app", OAuthClientType.Public, ["authorization_code"], [RedirectUri], [], null, "test"),
            CancellationToken.None);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        // Allow-listed for the deployment, but not one of this client's redirects.
        using var response = await client.GetAsync(AuthorizeUrl(registered.Record.ClientId, OtherAllowedRedirectUri));

        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_RegisteredClient_AcceptsOwnRedirectOutsideDeploymentAllowList_WhileUnregisteredClientIsRefused()
    {
        const string clientOwnedRedirect = "https://integrator.example.org/oauth/callback";
        var clients = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var registered = await clients.CreateAsync(
            new OAuthClientRegistration("Integrator app", OAuthClientType.Public, ["authorization_code"], [clientOwnedRedirect], [], null, "test"),
            CancellationToken.None);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        using var allowedResponse = await client.GetAsync(AuthorizeUrl(registered.Record.ClientId, clientOwnedRedirect));
        allowedResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        allowedResponse.Headers.Location!.AbsoluteUri.Should().StartWith($"{IdpAuthority}/authorize");

        // Unregistered client_id still falls back to the deployment allow-list and is rejected.
        using var refusedResponse = await client.GetAsync(AuthorizeUrl("unregistered-app", clientOwnedRedirect));
        await refusedResponse.AssertGeoServicesErrorAsync(400);
        refusedResponse.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /sharing/rest/oauth2/token")]
    public async Task Token_RegisteredClientCredentialsClient_SucceedsWhenEnableClientCredentialsFlagIsOff()
    {
        var scopes = _fixture.Services.GetRequiredService<IOAuthScopeCatalogue>();
        await scopes.DefineAsync(new OAuthScopeDefinition("features:read", "Read features", ["services:read"]), CancellationToken.None);
        var clients = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var registered = await clients.CreateAsync(
            new OAuthClientRegistration("Launch Stack integrator", OAuthClientType.Confidential, ["client_credentials"], [], ["features:read"], null, "test"),
            CancellationToken.None);

        // Under TestServer RemoteIpAddress is null, so HTTP reaches IP binding (invalid_request), not unsupported_grant_type.
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = registered.Record.ClientId,
            ["client_secret"] = registered.Secret!,
            ["scope"] = "features:read",
        });

        using var response = await client.PostAsync("/sharing/rest/oauth2/token", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("error").GetString().Should().Be("invalid_request");

        await using var scope = _fixture.Services.CreateAsyncScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<PortalOAuthTokenService>();
        var request = new PortalOAuthTokenRequest
        {
            GrantType = "client_credentials",
            ClientId = registered.Record.ClientId,
            ClientSecret = registered.Secret,
            Scope = "features:read",
            ClientIp = "203.0.113.10",
        };
        var issued = await tokenService.ExchangeAsync(request, string.Empty, CancellationToken.None);
        issued.Succeeded.Should().BeTrue();
        issued.AccessToken.Should().NotBeNullOrWhiteSpace();
        issued.Scope.Should().Be("features:read");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /sharing/rest/oauth2/token")]
    public async Task BrokerRefresh_ReverifiesWithIdpAndRejectsDisabledOrMismatchedSubject()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var refresher = scope.ServiceProvider.GetRequiredService<IPortalOAuthIdpRefresher>();
        var originalPrincipal = new PortalOAuthPrincipal
        {
            PrincipalId = "named.user@example.com",
            Username = "named.user@example.com",
            DisplayName = "Named User",
            Roles = ["org_user"],
            Source = new Honua.Core.Features.Authorization.Abstractions.PortalCredentialSource(
                Honua.Core.Features.Authorization.Abstractions.PortalCredentialSourceKind.FederatedToken,
                Reference: $"{IdpAuthority}|named.user@example.com",
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-1)),
        };

        var active = await refresher.RefreshAsync(
            new PortalOAuthIdpRefreshRequest("oidc", "valid-idp-refresh", originalPrincipal),
            CancellationToken.None);
        active.Status.Should().Be(PortalOAuthIdpRefreshStatus.Succeeded);
        active.Principal!.Source!.ExpiresAt!.Value.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(5));
        active.IdpRefreshToken.Should().Be("rotated-idp-refresh");

        var disabled = await refresher.RefreshAsync(
            new PortalOAuthIdpRefreshRequest("oidc", "disabled-idp-refresh", originalPrincipal),
            CancellationToken.None);
        disabled.Status.Should().Be(PortalOAuthIdpRefreshStatus.Rejected);
        disabled.Error.Should().Be("invalid_grant");

        var mismatchedSubject = await refresher.RefreshAsync(
            new PortalOAuthIdpRefreshRequest("oidc", "wrong-sub-idp-refresh", originalPrincipal),
            CancellationToken.None);
        mismatchedSubject.Status.Should().Be(PortalOAuthIdpRefreshStatus.Rejected);
        mismatchedSubject.Error.Should().Be("invalid_grant");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_DeletedRegisteredClient_IsRefusedWithoutRedirect()
    {
        var clients = _fixture.Services.GetRequiredService<IOAuthClientStore>();
        var registered = await clients.CreateAsync(
            new OAuthClientRegistration("Field app", OAuthClientType.Public, [], [RedirectUri], [], null, "test"),
            CancellationToken.None);
        await clients.DeleteAsync(registered.Record.Id, CancellationToken.None);
        using var client = _fixture.CreateClient(allowAutoRedirect: false);

        using var response = await client.GetAsync(AuthorizeUrl(registered.Record.ClientId, RedirectUri));

        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
    }

    private static string AuthorizeUrl(string clientId, string redirectUri)
        => QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["state"] = "client-state-xyz",
            ["code_challenge"] = "callback-e2e-challenge-value-0123456789abcdefghijk",
            ["code_challenge_method"] = "S256",
        });

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_MissingPkceChallenge_RedirectsErrorToClient()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var url = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "client-state-xyz",
            // No code_challenge: hard PKCE requirement rejects.
        });

        using var response = await client.GetAsync(url);

        // The redirect_uri is allow-listed, so per RFC 6749 the error is delivered to
        // the client redirect rather than as a bare 400.
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location;
        location.Should().NotBeNull();
        location!.GetLeftPart(UriPartial.Path).Should().Be(RedirectUri);
        QueryHelpers.ParseQuery(location.Query)["error"].ToString().Should().Be("invalid_request");
    }

    [IntegrationTheory]
    [InlineData("reject")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-nonce")]
    [InlineData("missing-nonce")]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_IdpExchangeFailure_RedirectsAccessDeniedToClient(string idpCode)
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var authorizeUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "client-state-xyz",
            ["code_challenge"] = "abc",
            ["code_challenge_method"] = "S256",
        });

        using var authorizeResponse = await client.GetAsync(authorizeUrl);
        authorizeResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var combinedState = QueryHelpers.ParseQuery(authorizeResponse.Headers.Location!.Query)["state"].ToString();

        var callbackUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/callback", new Dictionary<string, string?>
        {
            ["state"] = combinedState,
            ["code"] = idpCode,
        });

        using var callbackResponse = await client.GetAsync(callbackUrl);
        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = callbackResponse.Headers.Location;
        location.Should().NotBeNull();
        location!.GetLeftPart(UriPartial.Path).Should().Be(RedirectUri);
        var query = QueryHelpers.ParseQuery(location.Query);
        query["error"].ToString().Should().Be("access_denied");
        query["state"].ToString().Should().Be("client-state-xyz");
        query.ContainsKey("code").Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_IdpError_RedirectsThatErrorToClient()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var authorizeUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "client-state-xyz",
            ["code_challenge"] = "abc",
            ["code_challenge_method"] = "S256",
        });

        using var authorizeResponse = await client.GetAsync(authorizeUrl);
        authorizeResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var combinedState = QueryHelpers.ParseQuery(authorizeResponse.Headers.Location!.Query)["state"].ToString();

        var callbackUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/callback", new Dictionary<string, string?>
        {
            ["state"] = combinedState,
            ["error"] = "access_denied",
            ["error_description"] = "user cancelled",
        });

        using var callbackResponse = await client.GetAsync(callbackUrl);
        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = callbackResponse.Headers.Location;
        location.Should().NotBeNull();
        location!.GetLeftPart(UriPartial.Path).Should().Be(RedirectUri);
        var query = QueryHelpers.ParseQuery(location.Query);
        query["error"].ToString().Should().Be("access_denied");
        query["state"].ToString().Should().Be("client-state-xyz");
        query.ContainsKey("code").Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_MismatchedState_RefusesWithoutClientRedirect()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var state = await BeginAuthorizationAsync(client);
        var changedState = (state[0] == '0' ? "1" : "0") + state[1..];

        using var response = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = changedState, ["code"] = "mock-idp-authorization-code" }));

        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_IdpError_ReplayedStateRefusesWithoutClientRedirect()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var state = await BeginAuthorizationAsync(client);
        var callbackUrl = QueryHelpers.AddQueryString("/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = state, ["error"] = "access_denied" });

        using var firstResponse = await client.GetAsync(callbackUrl);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        using var replayResponse = await client.GetAsync(callbackUrl);

        await replayResponse.AssertGeoServicesErrorAsync(400);
        replayResponse.Headers.Location.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_UnknownOpaqueState_IsRejectedByBrokerWithoutClientRedirect()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        using var response = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = "opaque--state.0123456789abcdef", ["error"] = "access_denied" }));

        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Should().Contain("Authentication failed with the identity provider.")
            .And.NotContain(detail => detail != null && detail.Contains("SQL injection", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /sharing/rest/oauth2/callback")]
    public async Task Callback_NonOpaqueParameter_IsStillRejectedByInputScanner()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        var state = await BeginAuthorizationAsync(client);
        using var response = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?>
            {
                ["state"] = state,
                ["error"] = "access_denied",
                ["error_description"] = "opaque--description"
            }));

        await response.AssertGeoServicesErrorAsync(400);
        response.Headers.Location.Should().BeNull();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Should().Contain("SQL injection attempt detected in query parameter 'error_description'");

        // Scanner rejection happens before the broker consumes the valid session.
        using var retryResponse = await client.GetAsync(QueryHelpers.AddQueryString(
            "/sharing/rest/oauth2/callback",
            new Dictionary<string, string?> { ["state"] = state, ["error"] = "access_denied" }));
        retryResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        retryResponse.Headers.Location.Should().NotBeNull();
        var redirect = retryResponse.Headers.Location!;
        redirect.GetLeftPart(UriPartial.Path).Should().Be(RedirectUri);
        var query = QueryHelpers.ParseQuery(redirect.Query);
        query["error"].ToString().Should().Be("access_denied");
        query.ContainsKey("code").Should().BeFalse();
    }

    private static async Task<string> BeginAuthorizationAsync(HttpClient client)
    {
        var url = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "client-state-xyz",
            ["code_challenge"] = "abc",
            ["code_challenge_method"] = "S256",
        });
        using var response = await client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().NotBeNull();
        var state = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString();
        state.Should().MatchRegex("^[0-9a-f]{64}\\.[0-9a-f]{64}$");
        return state;
    }

    private static string CreateIdToken(string issuer = IdpAuthority, string? nonce = null, string subject = "named.user@example.com")
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(IdpSigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim>
        {
            new("sub", subject),
            new("name", "Named User"),
            new("email", subject),
            new("roles", "org_user"),
            new(ClaimTypes.Role, "org_user"),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };
        if (!string.IsNullOrWhiteSpace(nonce))
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Nonce, nonce));
        }

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: IdpClientId,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class MockOidcProviderHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                var discovery = JsonSerializer.Serialize(new
                {
                    authorization_endpoint = $"{IdpAuthority}/authorize",
                    token_endpoint = $"{IdpAuthority}/token",
                });
                return Task.FromResult(Json(discovery));
            }

            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                return Task.FromResult(HandleTokenExchange(request, cancellationToken));
            }

            return Task.FromResult(NotFound());
        }

        private static HttpResponseMessage HandleTokenExchange(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var form = request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var parsedForm = QueryHelpers.ParseQuery(form);
            if (string.Equals(parsedForm["grant_type"].ToString(), "refresh_token", StringComparison.Ordinal))
            {
                return HandleRefreshTokenGrant(parsedForm["refresh_token"].ToString());
            }

            var code = parsedForm["code"].ToString();
            if (string.Equals(code, "reject", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            const string codePrefix = "mock-idp-authorization-code:";
            var issuer = string.Equals(code, "wrong-issuer", StringComparison.Ordinal)
                ? "https://untrusted-idp.test"
                : IdpAuthority;
            string? nonce = code switch
            {
                "wrong-nonce" => "0000000000000000000000000000000000000000000000000000000000000000",
                "missing-nonce" => null,
                _ when code.StartsWith(codePrefix, StringComparison.Ordinal) => code[codePrefix.Length..],
                _ => "unused-nonce",
            };

            var tokenResponse = JsonSerializer.Serialize(new
            {
                access_token = "mock-idp-access-token",
                id_token = CreateIdToken(issuer, nonce),
                token_type = "Bearer",
                expires_in = 600,
            });
            return Json(tokenResponse);
        }

        private static HttpResponseMessage HandleRefreshTokenGrant(string refreshToken)
        {
            if (string.Equals(refreshToken, "disabled-idp-refresh", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            var refreshedSubject = string.Equals(refreshToken, "wrong-sub-idp-refresh", StringComparison.Ordinal)
                ? "different.user@example.com"
                : "named.user@example.com";
            var refreshedPayload = JsonSerializer.Serialize(new
            {
                access_token = "mock-idp-access-token-refreshed",
                id_token = CreateIdToken(IdpAuthority, nonce: null, subject: refreshedSubject),
                refresh_token = "rotated-idp-refresh",
                token_type = "Bearer",
                expires_in = 600,
            });
            return Json(refreshedPayload);
        }

        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
