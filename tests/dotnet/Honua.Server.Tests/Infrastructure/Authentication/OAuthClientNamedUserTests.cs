// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class OAuthClientNamedUserTests
{
    private const string RegisteredRedirect = "https://app.example.com/oauth/callback";
    private const string OtherOriginPath = "https://app.example.com/oauth/other";
    private const string Verifier = "named-user-pkce-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";

    [UnitTest]
    public async Task AuthorizePolicy_RegisteredClient_RequiresExactRedirectUriAndAllowedGrant()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero));
        var store = new InMemoryOAuthClientStore(clock);
        var created = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "web-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code", "refresh_token"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: clock.GetUtcNow().AddHours(1),
                CreatedBy: "test"),
            CancellationToken.None);

        var loaded = await store.FindByClientIdAsync(created.Record.ClientId, CancellationToken.None);
        loaded.Should().NotBeNull();

        var allowed = RegisteredOAuthClientPolicy.EvaluateAuthorize(loaded, RegisteredRedirect, clock.GetUtcNow());
        allowed.Succeeded.Should().BeTrue();
        allowed.IsRegistered.Should().BeTrue();

        var mismatch = RegisteredOAuthClientPolicy.EvaluateAuthorize(loaded, OtherOriginPath, clock.GetUtcNow());
        mismatch.Succeeded.Should().BeFalse();
        mismatch.RejectionKind.Should().Be(PortalOAuthClientRejectionKind.RedirectUriMismatch);
        mismatch.ErrorCode.Should().Be("invalid_request");

        var unregistered = RegisteredOAuthClientPolicy.EvaluateAuthorize(null, OtherOriginPath, clock.GetUtcNow());
        unregistered.Succeeded.Should().BeTrue();
        unregistered.IsRegistered.Should().BeFalse();
    }

    [UnitTest]
    public async Task AuthorizePolicy_RevokedOrExpiredClient_IsRefusedAsInactive()
    {
        var now = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var store = new InMemoryOAuthClientStore(clock);
        var created = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "expiring-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: now.AddMinutes(5),
                CreatedBy: "test"),
            CancellationToken.None);

        var revoked = created.Record with { RevokedAt = now.AddMinutes(-1) };
        var revokedCheck = RegisteredOAuthClientPolicy.EvaluateAuthorize(revoked, RegisteredRedirect, now);
        revokedCheck.Succeeded.Should().BeFalse();
        revokedCheck.RejectionKind.Should().Be(PortalOAuthClientRejectionKind.InactiveClient);
        revokedCheck.ErrorCode.Should().Be("invalid_client");

        clock.Advance(TimeSpan.FromMinutes(5));
        var expired = await store.FindByClientIdAsync(created.Record.ClientId, CancellationToken.None);
        var expiredCheck = RegisteredOAuthClientPolicy.EvaluateAuthorize(expired, RegisteredRedirect, clock.GetUtcNow());
        expiredCheck.Succeeded.Should().BeFalse();
        expiredCheck.RejectionKind.Should().Be(PortalOAuthClientRejectionKind.InactiveClient);
        expiredCheck.ErrorCode.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task Exchange_RegisteredClientWithoutAuthorizationCodeGrant_ReturnsUnauthorizedClient()
    {
        var (service, oauthStore, clientStore, _) = CreateHarness();
        var created = await clientStore.CreateAsync(
            new OAuthClientRegistration(
                Name: "m2m-only",
                ClientType: OAuthClientType.Confidential,
                AllowedGrantTypes: ["client_credentials"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);

        var code = await SeedRegisteredCodeAsync(oauthStore, created.Record.ClientId, RegisteredRedirect);
        var result = await service.ExchangeAsync(
            CodeRequest(created.Record.ClientId, code, RegisteredRedirect),
            RegisteredRedirect,
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("unauthorized_client");
    }

    [UnitTest]
    public async Task Exchange_RegisteredClientWithoutRefreshGrant_OmitsRefreshTokenAndRefusesRefresh()
    {
        var (service, oauthStore, clientStore, _) = CreateHarness();
        var created = await clientStore.CreateAsync(
            new OAuthClientRegistration(
                Name: "no-refresh-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);

        var code = await SeedRegisteredCodeAsync(oauthStore, created.Record.ClientId, RegisteredRedirect);
        var exchange = await service.ExchangeAsync(
            CodeRequest(created.Record.ClientId, code, RegisteredRedirect),
            RegisteredRedirect,
            CancellationToken.None);

        exchange.Succeeded.Should().BeTrue();
        exchange.AccessToken.Should().NotBeNullOrWhiteSpace();
        exchange.RefreshToken.Should().BeNull("refresh_token is not in the client's allowed grant types");

        var seededRefresh = await SeedRegisteredRefreshAsync(oauthStore, created.Record.ClientId);
        var refresh = await service.ExchangeAsync(
            RefreshRequest(created.Record.ClientId, seededRefresh),
            RegisteredRedirect,
            CancellationToken.None);

        refresh.Succeeded.Should().BeFalse();
        refresh.Error.Should().Be("unauthorized_client");
    }

    [UnitTest]
    public async Task ExchangeAndRefresh_RegisteredClientExpired_IsRefused()
    {
        var (service, oauthStore, clientStore, clock) = CreateHarness();
        var created = await CreateExpiringClientAsync(clientStore, clock.GetUtcNow().AddMinutes(10));
        var validCode = await SeedRegisteredCodeAsync(oauthStore, created.Record.ClientId, RegisteredRedirect);
        var firstExchange = await service.ExchangeAsync(
            CodeRequest(created.Record.ClientId, validCode, RegisteredRedirect),
            RegisteredRedirect,
            CancellationToken.None);
        firstExchange.Succeeded.Should().BeTrue();

        clock.Advance(TimeSpan.FromMinutes(11));
        var expiredCode = await SeedRegisteredCodeAsync(oauthStore, created.Record.ClientId, RegisteredRedirect);
        var expiredExchange = await service.ExchangeAsync(
            CodeRequest(created.Record.ClientId, expiredCode, RegisteredRedirect),
            RegisteredRedirect,
            CancellationToken.None);
        expiredExchange.Succeeded.Should().BeFalse();
        expiredExchange.Error.Should().Be("invalid_client");

        var expiredRefresh = await service.ExchangeAsync(
            RefreshRequest(created.Record.ClientId, firstExchange.RefreshToken!),
            RegisteredRedirect,
            CancellationToken.None);
        expiredRefresh.Succeeded.Should().BeFalse();
        expiredRefresh.Error.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task Refresh_RegisteredClientDeleted_DoesNotFallBackToUnregistered()
    {
        var (service, oauthStore, clientStore, clock) = CreateHarness();
        var created = await CreateExpiringClientAsync(clientStore, clock.GetUtcNow().AddHours(1));
        var refreshToken = await SeedRegisteredRefreshAsync(oauthStore, created.Record.ClientId);

        await clientStore.DeleteAsync(created.Record.Id, CancellationToken.None);

        var deletedRefresh = await service.ExchangeAsync(
            RefreshRequest(created.Record.ClientId, refreshToken),
            RegisteredRedirect,
            CancellationToken.None);
        deletedRefresh.Succeeded.Should().BeFalse();
        deletedRefresh.Error.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task ExchangeAndRefresh_UnregisteredClient_KeepsExistingNamedUserBehaviour()
    {
        var (service, oauthStore, _, _) = CreateHarness();
        var code = await SeedUnregisteredCodeAsync(oauthStore, "arcgispro", OtherOriginPath);

        var exchange = await service.ExchangeAsync(
            CodeRequest("arcgispro", code, OtherOriginPath),
            OtherOriginPath,
            CancellationToken.None);
        exchange.Succeeded.Should().BeTrue();
        exchange.RefreshToken.Should().NotBeNullOrWhiteSpace();

        var refresh = await service.ExchangeAsync(
            RefreshRequest("arcgispro", exchange.RefreshToken!),
            OtherOriginPath,
            CancellationToken.None);
        refresh.Succeeded.Should().BeTrue();
        refresh.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    private static (
        PortalOAuthTokenService Service,
        PortalOAuthStore OAuthStore,
        InMemoryOAuthClientStore ClientStore,
        MutableTimeProvider Clock) CreateHarness()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var tokens = new InMemorySecurityTokenStore();
        var issuer = new PortalTokenIssuer(tokens, NullLogger<PortalTokenIssuer>.Instance);
        var oauthStore = new PortalOAuthStore(tokens, NullLogger<PortalOAuthStore>.Instance);
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        var clientStore = new InMemoryOAuthClientStore(clock);
        var scopeCatalogue = new InMemoryOAuthScopeCatalogue();
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = false,
            OAuth2 = new PortalOAuth2Options { RequirePkce = true, RotateRefreshTokens = true },
        });
        var jwtService = new PortalJwtAccessTokenService(issuer, options);
        var federation = new ClientCredentialsFederationService(new NoopHttpClientFactory(), options);
        var service = new PortalOAuthTokenService(
            issuer,
            oauthStore,
            apiKeyStore,
            clientStore,
            scopeCatalogue,
            jwtService,
            federation,
            options,
            membershipSource: null,
            timeProvider: clock);
        return (service, oauthStore, clientStore, clock);
    }

    private static Task<OAuthClientCreateResult> CreateExpiringClientAsync(
        InMemoryOAuthClientStore clientStore,
        DateTimeOffset expiresAt)
        => clientStore.CreateAsync(
            new OAuthClientRegistration(
                Name: "ephemeral-spa",
                ClientType: OAuthClientType.Public,
                AllowedGrantTypes: ["authorization_code", "refresh_token"],
                RedirectUris: [RegisteredRedirect],
                AllowedScopes: [],
                ExpiresAt: expiresAt,
                CreatedBy: "test"),
            CancellationToken.None);

    private static Task<string> SeedRegisteredCodeAsync(
        PortalOAuthStore store,
        string clientId,
        string redirectUri)
        => store.CreateAuthorizationCodeAsync(
            CreateAuthorizationCode(clientId, redirectUri, PortalOAuthClientRegistrationKind.Registered),
            CancellationToken.None);

    private static Task<string> SeedUnregisteredCodeAsync(
        PortalOAuthStore store,
        string clientId,
        string redirectUri)
        => store.CreateAuthorizationCodeAsync(
            CreateAuthorizationCode(clientId, redirectUri, PortalOAuthClientRegistrationKind.Unregistered),
            CancellationToken.None);

    private static PortalOAuthAuthorizationCode CreateAuthorizationCode(
        string clientId,
        string redirectUri,
        PortalOAuthClientRegistrationKind registration)
    {
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
        return new PortalOAuthAuthorizationCode
        {
            ClientId = clientId,
            RedirectUri = redirectUri,
            CodeChallenge = challenge,
            CodeChallengeMethod = "S256",
            IsRegisteredClient = registration == PortalOAuthClientRegistrationKind.Registered,
            Principal = new PortalOAuthPrincipal
            {
                PrincipalId = "named.user@example.com",
                DisplayName = "Named User",
                Roles = ["org_user"],
            },
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
    }

    private static Task<string> SeedRegisteredRefreshAsync(PortalOAuthStore store, string clientId)
        => store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = clientId,
                ClientType = PortalTokenClientType.Referer,
                BindingValue = RegisteredRedirect,
                IssuedAt = DateTimeOffset.UtcNow,
                IsRegisteredClient = true,
                Principal = new PortalOAuthPrincipal
                {
                    PrincipalId = "named.user@example.com",
                    DisplayName = "Named User",
                    Roles = ["org_user"],
                },
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            },
            CancellationToken.None);

    private static PortalOAuthTokenRequest CodeRequest(string clientId, string code, string redirectUri)
        => new(
            GrantType: "authorization_code",
            Code: code,
            CodeVerifier: Verifier,
            RedirectUri: redirectUri,
            ClientId: clientId,
            RefreshToken: null,
            IncludeRefreshToken: true);

    private static PortalOAuthTokenRequest RefreshRequest(string clientId, string refreshToken)
        => new(
            GrantType: "refresh_token",
            Code: null,
            CodeVerifier: null,
            RedirectUri: null,
            ClientId: clientId,
            RefreshToken: refreshToken,
            IncludeRefreshToken: true);

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class NoopHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException("Unexpected outbound HTTP call.");
    }
}
