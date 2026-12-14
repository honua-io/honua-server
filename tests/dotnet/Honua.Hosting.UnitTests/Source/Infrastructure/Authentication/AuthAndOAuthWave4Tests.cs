// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class AuthAndOAuthWave4Tests
{
    private const string RedirectUri = "https://app.example.com/oauth/callback";
    private const string Referer = "https://wave4.example/";
    private const string BootstrapAdminPassword = "Wave4-AdminPassword-12345!";
    private const string OperatorSigningKey = "wave4-operator-bearer-signing-key-at-least-32-bytes";
    private const string PkceVerifier = "wave4-pkce-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";

    [UnitTest]
    public async Task AuthorizationCode_ConfidentialClientMissingOrWrongSecret_ReturnsInvalidClientWithoutConsumingCode()
    {
        var harness = CreateOAuthHarness();
        var client = await RegisterClientAsync(harness.ClientStore, OAuthClientType.Confidential, ["authorization_code", "refresh_token"]);
        var code = await CreateCodeAsync(harness.OAuthStore, client.Record.ClientId);

        var missingSecret = await harness.TokenService.ExchangeAsync(
            BuildCodeRequest(code, client.Record.ClientId, clientSecret: null),
            requestBinding: Referer,
            CancellationToken.None);
        missingSecret.Succeeded.Should().BeFalse();
        missingSecret.Error.Should().Be("invalid_client");

        var wrongSecret = await harness.TokenService.ExchangeAsync(
            BuildCodeRequest(code, client.Record.ClientId, clientSecret: "secret_wrong_value"),
            requestBinding: Referer,
            CancellationToken.None);
        wrongSecret.Succeeded.Should().BeFalse();
        wrongSecret.Error.Should().Be("invalid_client");

        var validExchange = await harness.TokenService.ExchangeAsync(
            BuildCodeRequest(code, client.Record.ClientId, client.Secret),
            requestBinding: Referer,
            CancellationToken.None);
        validExchange.Succeeded.Should().BeTrue("failed confidential client auth must not consume the authorization code");
        validExchange.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshToken_ConfidentialClientRequiresValidSecret(bool rotateRefreshTokens)
    {
        var harness = CreateOAuthHarness(rotateRefreshTokens: rotateRefreshTokens);
        var client = await RegisterClientAsync(harness.ClientStore, OAuthClientType.Confidential, ["authorization_code", "refresh_token"]);
        var code = await CreateCodeAsync(harness.OAuthStore, client.Record.ClientId);

        var initial = await harness.TokenService.ExchangeAsync(
            BuildCodeRequest(code, client.Record.ClientId, client.Secret),
            requestBinding: Referer,
            CancellationToken.None);
        initial.Succeeded.Should().BeTrue();
        initial.RefreshToken.Should().NotBeNullOrWhiteSpace();

        var missingSecret = await harness.TokenService.ExchangeAsync(
            BuildRefreshRequest(initial.RefreshToken!, client.Record.ClientId, clientSecret: null),
            requestBinding: Referer,
            CancellationToken.None);
        missingSecret.Succeeded.Should().BeFalse();
        missingSecret.Error.Should().Be("invalid_client");

        var wrongSecret = await harness.TokenService.ExchangeAsync(
            BuildRefreshRequest(initial.RefreshToken!, client.Record.ClientId, clientSecret: "secret_invalid"),
            requestBinding: Referer,
            CancellationToken.None);
        wrongSecret.Succeeded.Should().BeFalse();
        wrongSecret.Error.Should().Be("invalid_client");

        var validRefresh = await harness.TokenService.ExchangeAsync(
            BuildRefreshRequest(initial.RefreshToken!, client.Record.ClientId, client.Secret),
            requestBinding: Referer,
            CancellationToken.None);
        validRefresh.Succeeded.Should().BeTrue();
        validRefresh.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public async Task AuthorizationCodeAndRefresh_PublicClientWithoutSecret_Succeeds()
    {
        var harness = CreateOAuthHarness();
        var client = await RegisterClientAsync(harness.ClientStore, OAuthClientType.Public, ["authorization_code", "refresh_token"]);
        var code = await CreateCodeAsync(harness.OAuthStore, client.Record.ClientId);

        var issued = await harness.TokenService.ExchangeAsync(
            BuildCodeRequest(code, client.Record.ClientId, clientSecret: null),
            requestBinding: Referer,
            CancellationToken.None);
        issued.Succeeded.Should().BeTrue();
        issued.RefreshToken.Should().NotBeNullOrWhiteSpace();

        var refreshed = await harness.TokenService.ExchangeAsync(
            BuildRefreshRequest(issued.RefreshToken!, client.Record.ClientId, clientSecret: null),
            requestBinding: Referer,
            CancellationToken.None);
        refreshed.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public async Task InMemorySecurityTokenStore_TryUpdateAsync_RefusesRevokedAndExpiredTokens()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemorySecurityTokenStore(clock);
        var key = new SecurityTokenKey(SecurityTokenKind.AdminSession, "session-1");

        await store.StoreAsync(key, "v1"u8.ToArray(), TimeSpan.FromMinutes(10), CancellationToken.None);
        (await store.TryUpdateAsync(key, "v2"u8.ToArray(), TimeSpan.FromMinutes(10), CancellationToken.None))
            .Should().BeTrue();
        Encoding.UTF8.GetString((await store.FindAsync(key, CancellationToken.None))!.Payload)
            .Should().Be("v2");

        await store.RevokeAsync(key, CancellationToken.None);
        (await store.TryUpdateAsync(key, "v3"u8.ToArray(), TimeSpan.FromMinutes(10), CancellationToken.None))
            .Should().BeFalse();
        (await store.FindAsync(key, CancellationToken.None)).Should().BeNull();

        var expiringKey = new SecurityTokenKey(SecurityTokenKind.AdminSession, "session-2");
        await store.StoreAsync(expiringKey, "v1"u8.ToArray(), TimeSpan.FromMinutes(1), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(2));
        (await store.TryUpdateAsync(expiringKey, "v2"u8.ToArray(), TimeSpan.FromMinutes(10), CancellationToken.None))
            .Should().BeFalse();
        (await store.FindAsync(expiringKey, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task AdminAuthSessionStore_UpdateAfterRevocation_ReturnsFalseWithoutResurrectingSession()
    {
        var tokens = new InMemorySecurityTokenStore();
        var store = new AdminAuthSessionStore(tokens, NullLogger<AdminAuthSessionStore>.Instance);
        var session = new AdminAuthAuthenticatedSession
        {
            Origin = AdminAuthSessionOrigin.InteractiveOidc,
            ProviderKey = "generic",
            AccessToken = "access-1",
            IdToken = "id-1",
            RefreshToken = "refresh-1",
            CredentialExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Claims = [new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = "alice" }],
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };

        var sessionId = await store.CreateAuthenticatedSessionAsync(session, CancellationToken.None);
        await store.RemoveAuthenticatedSessionAsync(sessionId, CancellationToken.None);

        var updated = await store.UpdateAuthenticatedSessionAsync(sessionId, session, CancellationToken.None);

        updated.Should().BeFalse();
        (await store.GetAuthenticatedSessionAsync(sessionId, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task PortalOAuthTokenService_NonRotatingRefreshRevokedDuringIdpRefresh_ReturnsInvalidGrantAndStaysRevoked()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var revokingRefresher = new RevokingIdpRefresher();
        var harness = CreateOAuthHarness(rotateRefreshTokens: false, idpRefresher: revokingRefresher, timeProvider: clock);

        var principal = CreatePrincipal();
        var refreshToken = await harness.OAuthStore.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientType = PortalTokenClientType.Referer,
                BindingValue = Referer,
                ClientId = "desktop-client",
                Principal = principal,
                IssuedAt = clock.GetUtcNow(),
                ExpiresAt = clock.GetUtcNow().AddDays(30),
                ProviderKey = "generic",
                IdpRefreshToken = "idp-refresh-1",
            },
            CancellationToken.None);

        revokingRefresher.OnRefresh = async ct =>
        {
            await harness.OAuthStore.RemoveRefreshTokenAsync(refreshToken, ct);
            return PortalOAuthIdpRefreshResult.Succeeded(principal, "idp-refresh-2");
        };

        var result = await harness.TokenService.ExchangeAsync(
            BuildRefreshRequest(refreshToken, "desktop-client", clientSecret: null),
            requestBinding: Referer,
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_grant");
        (await harness.OAuthStore.GetRefreshTokenAsync(refreshToken, CancellationToken.None)).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Bearer   ")]
    [InlineData("  Bearer  ")]
    [InlineData("  Bearer invalid.jwt.token")]
    public async Task AuthorizationBearer_BareOrLeadingWhitespace_FailsClosedOnNonEndpointOwnedPaths(string authorization)
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());

        var context = CreatePortalContext(services, "/ogc/features/collections");
        context.Request.Headers.Authorization = authorization;
        await RunPortalMiddlewareAsync(context);

        context.User.Identity?.IsAuthenticated.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(context).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("/scim/v2/Users")]
    [InlineData("/mcp")]
    [InlineData("/sharing/rest/oauth2/userinfo")]
    [InlineData("/internal/control-plane/scheduled-tick")]
    [InlineData("/api/v1/cloud-demo/reset")]
    public async Task AuthorizationBearer_EndpointOwnedPaths_RemainUnmarkedForBareOrConflictingHeaders(string path)
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());

        var bare = CreatePortalContext(services, path);
        bare.Request.Headers.Authorization = "Bearer   ";
        await RunPortalMiddlewareAsync(bare);
        ApiKeyAuthenticationFailure.HasFailure(bare).Should().BeFalse();

        var conflicting = CreatePortalContext(services, path);
        conflicting.Request.Headers.Authorization = new StringValues(["Bearer token-a", "Bearer token-b"]);
        await RunPortalMiddlewareAsync(conflicting);
        ApiKeyAuthenticationFailure.HasFailure(conflicting).Should().BeFalse();
    }

    [UnitTest]
    public async Task AuthorizationBearer_ConflictingRepeatedHeaders_FailsClosedEvenWhenFirstIsValid()
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());
        var issued = await services.GetRequiredService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest("alice", "Alice", null, ["reader"], PortalTokenClientType.Referer, Referer, DateTimeOffset.UtcNow.AddMinutes(5)),
            CancellationToken.None);

        var context = CreatePortalContext(services, "/ogc/features/collections");
        context.Request.Headers.Authorization = new StringValues(["Bearer " + issued.Token, "Bearer revoked-or-invalid"]);
        await RunPortalMiddlewareAsync(context);

        context.User.Identity?.IsAuthenticated.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(context).Should().BeTrue();
    }

    [UnitTest]
    public async Task AuthorizationBearer_InvalidBesideValidApiKey_FailsClosedWhileValidJwtUserStaysUnmarked()
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());

        var besideApiKey = CreatePortalContext(services, "/ogc/features/collections");
        besideApiKey.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "api-user")], AuthenticationExtensions.ApiKeyScheme));
        besideApiKey.Request.Headers.Authorization = "Bearer invalid-token";
        await RunPortalMiddlewareAsync(besideApiKey);

        ApiKeyAuthenticationFailure.HasFailure(besideApiKey).Should().BeTrue();

        var besideJwt = CreatePortalContext(services, "/ogc/features/collections");
        var jwtIdentity = new ClaimsIdentity([new Claim("sub", "oidc-user")], "AuthenticationTypes.Federation");
        CanonicalSecurityActor.StampFrameworkClaim(jwtIdentity, CanonicalSecurityActor.AuthenticationSchemeClaim, OidcAuthenticationExtensions.JwtBearerScheme);
        besideJwt.User = new ClaimsPrincipal(jwtIdentity);
        besideJwt.Request.Headers.Authorization = "Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJvaWRjLXVzZXIifQ.c2ln";
        await RunPortalMiddlewareAsync(besideJwt);

        ApiKeyAuthenticationFailure.HasFailure(besideJwt).Should().BeFalse();
    }

    [UnitTest]
    public async Task OperatorBearerAuthenticationHandler_LeadingWhitespaceAndConflictingRepeatedHeaders_EnforcesFailClosedParity()
    {
        var tokenService = new OperatorBearerTokenService(Options.Create(new OperatorBearerOptions
        {
            Enabled = true,
            SigningKey = OperatorSigningKey,
            Issuer = OperatorBearerOptions.DefaultIssuer,
            Audience = OperatorBearerOptions.DefaultAudience,
            MaxLifetimeMinutes = 30,
        }));
        var apiKeyOptions = new ApiKeyAuthenticationOptions
        {
            EnvironmentName = "Test",
            AdminPassword = BootstrapAdminPassword,
        };
        var validToken = tokenService.Issue(
            [
                new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString() },
                new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = "admin" },
            ],
            DateTimeOffset.UtcNow.AddMinutes(10),
            tokenService.CreateAdminPasswordBinding(BootstrapAdminPassword))!.Token;
        var forgedHeader = WebEncoders.Base64UrlEncode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray());
        var forgedPayload = WebEncoders.Base64UrlEncode("""{"iss":"honua-operator-bearer","aud":"honua-admin-api","sub":"attacker"}"""u8.ToArray());
        var forgedToken = $"{forgedHeader}.{forgedPayload}.invalid-signature";

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOptions<ApiKeyAuthenticationOptions>>(Options.Create(apiKeyOptions))
            .BuildServiceProvider();

        // Valid bearer with leading whitespace and identical repeated headers still authenticates.
        var validLeading = CreateOperatorBearerContext(services, "/ogc/features/collections", "  Bearer " + validToken);
        var validLeadingResult = await AuthenticateOperatorBearerAsync(tokenService, validLeading);
        validLeadingResult.Succeeded.Should().BeTrue();
        ApiKeyAuthenticationFailure.HasFailure(validLeading).Should().BeFalse();

        var validRepeated = CreateOperatorBearerContext(services, "/ogc/features/collections", new StringValues(["Bearer " + validToken, "  Bearer " + validToken]));
        var validRepeatedResult = await AuthenticateOperatorBearerAsync(tokenService, validRepeated);
        validRepeatedResult.Succeeded.Should().BeTrue();
        ApiKeyAuthenticationFailure.HasFailure(validRepeated).Should().BeFalse();

        // Forged bearer with leading whitespace, bare bearer, and conflicting repeated headers fail closed.
        foreach (var refusedHeader in new StringValues[]
        {
            "  Bearer " + forgedToken,
            "  Bearer   ",
            new StringValues(["Bearer " + validToken, "Bearer " + forgedToken]),
        })
        {
            var refused = CreateOperatorBearerContext(services, "/ogc/features/collections", refusedHeader);
            var refusedResult = await AuthenticateOperatorBearerAsync(tokenService, refused);
            refusedResult.Succeeded.Should().BeFalse();
            refusedResult.None.Should().BeFalse();
            ApiKeyAuthenticationFailure.HasFailure(refused).Should().BeTrue();
        }

        // Endpoint-owned bearer paths stay unmarked on refusal so the endpoint owns its contract.
        var mcpConflicting = CreateOperatorBearerContext(services, "/mcp", new StringValues(["Bearer " + validToken, "Bearer " + forgedToken]));
        var mcpResult = await AuthenticateOperatorBearerAsync(tokenService, mcpConflicting);
        mcpResult.Succeeded.Should().BeFalse();
        mcpResult.None.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(mcpConflicting).Should().BeFalse();
    }

    private static OAuthHarness CreateOAuthHarness(
        bool rotateRefreshTokens = true,
        IPortalOAuthIdpRefresher? idpRefresher = null,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var tokenStore = new InMemorySecurityTokenStore(clock);
        var clientStore = new InMemoryOAuthClientStore(clock);
        var oauthStore = new PortalOAuthStore(tokenStore, NullLogger<PortalOAuthStore>.Instance, clock);
        var tokenIssuer = new PortalTokenIssuer(tokenStore, NullLogger<PortalTokenIssuer>.Instance);
        var tokenOptions = Options.Create(new PortalTokenAuthenticationOptions
        {
            Enabled = true,
            OAuth2 = new PortalOAuth2Options
            {
                RequirePkce = true,
                RotateRefreshTokens = rotateRefreshTokens,
            },
        });
        var jwtService = new PortalJwtAccessTokenService(tokenIssuer, tokenOptions);
        var federation = new ClientCredentialsFederationService(Substitute.For<IHttpClientFactory>(), tokenOptions);
        var tokenService = new PortalOAuthTokenService(
            tokenIssuer,
            oauthStore,
            new InMemoryAdminApiKeyStore(),
            clientStore,
            new InMemoryOAuthScopeCatalogue(),
            jwtService,
            federation,
            tokenOptions)
        {
            IdpRefresher = idpRefresher,
            TimeProvider = clock,
        };
        return new OAuthHarness(clientStore, oauthStore, tokenService);
    }

    private static Task<OAuthClientCreateResult> RegisterClientAsync(
        InMemoryOAuthClientStore store,
        OAuthClientType clientType,
        string[] grantTypes)
        => store.CreateAsync(
            new OAuthClientRegistration("Wave4 client", clientType, grantTypes, [RedirectUri], [], null, "admin"),
            CancellationToken.None);

    private static Task<string> CreateCodeAsync(PortalOAuthStore store, string clientId)
    {
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(PkceVerifier)));
        return store.CreateAuthorizationCodeAsync(
            new PortalOAuthAuthorizationCode
            {
                ClientId = clientId,
                RedirectUri = RedirectUri,
                CodeChallenge = challenge,
                CodeChallengeMethod = "S256",
                Principal = CreatePrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            CancellationToken.None);
    }

    private static PortalOAuthPrincipal CreatePrincipal() => new()
    {
        PrincipalId = "alice",
        Username = "alice",
        DisplayName = "Alice",
        TenantId = "tenant-a",
        Roles = ["reader"],
    };

    private static PortalOAuthTokenRequest BuildCodeRequest(string code, string clientId, string? clientSecret) => new(
        GrantType: "authorization_code",
        Code: code,
        CodeVerifier: PkceVerifier,
        RedirectUri: RedirectUri,
        ClientId: clientId,
        RefreshToken: null,
        IncludeRefreshToken: true,
        ClientSecret: clientSecret,
        Scope: null,
        ClientIp: "198.51.100.10");

    private static PortalOAuthTokenRequest BuildRefreshRequest(string refreshToken, string clientId, string? clientSecret) => new(
        GrantType: "refresh_token",
        Code: null,
        CodeVerifier: null,
        RedirectUri: null,
        ClientId: clientId,
        RefreshToken: refreshToken,
        IncludeRefreshToken: true,
        ClientSecret: clientSecret,
        Scope: null,
        ClientIp: "198.51.100.10");

    private static ServiceProvider CreatePortalTokenServices(InMemoryAdminApiKeyStore store)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<ISecurityTokenStore, InMemorySecurityTokenStore>();
        services.AddSingleton<IPortalTokenIssuer, PortalTokenIssuer>();
        services.AddSingleton(new ApiKeyAuthenticationDependencies(
            Options.Create(new ApiKeyAuthenticationOptions
            {
                EnvironmentName = "Production",
                AdminPassword = BootstrapAdminPassword,
            }),
            secretResolver: null,
            adminApiKeyStore: store));
        services.AddAuthentication(PortalTokenAuthenticationExtensions.PortalTokenScheme)
            .AddScheme<AuthenticationSchemeOptions, PortalTokenAuthenticationHandler>(
                PortalTokenAuthenticationExtensions.PortalTokenScheme, _ => { });
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateOperatorBearerContext(
        IServiceProvider services,
        string path,
        StringValues authorization)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        context.Request.Headers.Authorization = authorization;
        return context;
    }

    private static async Task<AuthenticateResult> AuthenticateOperatorBearerAsync(
        OperatorBearerTokenService tokenService,
        HttpContext context)
    {
        var schemes = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        schemes.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
        var handler = new OperatorBearerAuthenticationHandler(
            schemes,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            tokenService);
        await handler.InitializeAsync(
            new AuthenticationScheme(OidcAuthenticationExtensions.OperatorBearerScheme, null, typeof(OperatorBearerAuthenticationHandler)),
            context);
        return await handler.AuthenticateAsync();
    }

    private static DefaultHttpContext CreatePortalContext(IServiceProvider services, string path)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Headers.Referer = Referer;
        return context;
    }

    private static async Task RunPortalMiddlewareAsync(HttpContext context)
    {
        await using var scope = context.RequestServices.CreateAsyncScope();
        context.RequestServices = scope.ServiceProvider;
        var options = Substitute.For<IOptionsMonitor<PortalTokenAuthenticationOptions>>();
        options.CurrentValue.Returns(new PortalTokenAuthenticationOptions { Enabled = true });
        var middleware = new PortalTokenAuthenticationMiddleware(_ => Task.CompletedTask, options);
        await middleware.InvokeAsync(context);
    }

    private sealed record OAuthHarness(
        InMemoryOAuthClientStore ClientStore,
        PortalOAuthStore OAuthStore,
        PortalOAuthTokenService TokenService);

    private sealed class RevokingIdpRefresher : IPortalOAuthIdpRefresher
    {
        public Func<CancellationToken, Task<PortalOAuthIdpRefreshResult>>? OnRefresh { get; set; }

        public Task<PortalOAuthIdpRefreshResult> RefreshAsync(
            PortalOAuthIdpRefreshRequest request,
            CancellationToken cancellationToken)
            => OnRefresh!(cancellationToken);
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
