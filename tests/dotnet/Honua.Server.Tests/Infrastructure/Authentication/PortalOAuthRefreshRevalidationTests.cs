// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class PortalOAuthRefreshRevalidationTests
{
    private const string ClientId = "arcgis-client";
    private const string PkceVerifier = "registered-client-pkce-verifier-0123456789-abcdefghij";

    [UnitTest]
    public async Task Rotation_DoesNotExtendTheOriginalRefreshLifetime()
    {
        var harness = CreateHarness();
        var originalExpiry = DateTimeOffset.UtcNow.AddDays(2);
        var refresh = await SeedRefreshAsync(harness.Store, originalExpiry, roles: ["admin"]);

        var result = await harness.Service.ExchangeAsync(Refresh(refresh), "binding", CancellationToken.None);
        var rotated = await harness.Store.GetRefreshTokenAsync(result.RefreshToken, CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorDescription);
        Assert.NotNull(rotated);
        Assert.Equal(originalExpiry, rotated!.ExpiresAt);
        Assert.True(rotated.ExpiresAt < DateTimeOffset.UtcNow.AddDays(30));
    }

    [UnitTest]
    public async Task Refresh_ReplacesRolesAndRejectsInactiveOrFailingMembership()
    {
        var inactive = new ScriptedMembership(new PrincipalMembership(false, ["admin"]));
        var inactiveHarness = CreateHarness(inactive);
        var inactiveToken = await SeedRefreshAsync(inactiveHarness.Store, DateTimeOffset.UtcNow.AddDays(2), ["admin"]);
        var inactiveResult = await inactiveHarness.Service.ExchangeAsync(Refresh(inactiveToken), "binding", CancellationToken.None);
        Assert.False(inactiveResult.Succeeded);
        Assert.Equal("invalid_grant", inactiveResult.Error);
        Assert.NotNull(await inactiveHarness.Store.GetRefreshTokenAsync(inactiveToken, CancellationToken.None));

        var demoted = new ScriptedMembership(new PrincipalMembership(true, ["viewer"]));
        var demotedHarness = CreateHarness(demoted);
        var demotedToken = await SeedRefreshAsync(demotedHarness.Store, DateTimeOffset.UtcNow.AddDays(2), ["admin"]);
        var demotedResult = await demotedHarness.Service.ExchangeAsync(Refresh(demotedToken), "binding", CancellationToken.None);
        Assert.True(demotedResult.Succeeded, demotedResult.ErrorDescription);
        var validation = await demotedHarness.Issuer.ValidateAsync(
            demotedResult.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: null),
            CancellationToken.None);
        Assert.NotNull(validation);
        Assert.True(validation!.Principal.IsInRole("viewer"));
        Assert.False(validation.Principal.IsInRole("admin"));

        var failing = new ScriptedMembership(exception: new InvalidOperationException("store down"));
        var failingHarness = CreateHarness(failing);
        var failingToken = await SeedRefreshAsync(failingHarness.Store, DateTimeOffset.UtcNow.AddDays(2), ["admin"]);
        var failingResult = await failingHarness.Service.ExchangeAsync(Refresh(failingToken), "binding", CancellationToken.None);
        Assert.False(failingResult.Succeeded);
        Assert.Equal("invalid_grant", failingResult.Error);
    }

    [UnitTest]
    public async Task Refresh_ClampsAccessTokenToTheSourceExpiry()
    {
        var harness = CreateHarness();
        var sourceExpiry = DateTimeOffset.UtcNow.AddSeconds(45);
        var refresh = await SeedRefreshAsync(
            harness.Store,
            DateTimeOffset.UtcNow.AddDays(2),
            ["viewer"],
            sourceExpiry);

        var result = await harness.Service.ExchangeAsync(Refresh(refresh), "binding", CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorDescription);
        Assert.InRange(result.ExpiresInSeconds, 1, 120);
    }

    [UnitTest]
    public async Task Revocation_RejectsTokensIssuedBeforeTheMarker()
    {
        var harness = CreateHarness();
        var refresh = await SeedRefreshAsync(harness.Store, DateTimeOffset.UtcNow.AddDays(2), ["admin"]);
        await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
            harness.Store,
            new ManagedUser
            {
                UserId = "user@example.com",
                DisplayName = "Test User",
                ProvisioningSource = "oidc",
                ExternalId = "subject-1",
                ExternalIssuer = "https://idp.example",
            },
            CancellationToken.None);

        var revoked = await harness.Service.ExchangeAsync(Refresh(refresh), "binding", CancellationToken.None);
        Assert.False(revoked.Succeeded);
        Assert.Equal("invalid_grant", revoked.Error);

        var fresh = await SeedRefreshAsync(
            harness.Store,
            DateTimeOffset.UtcNow.AddDays(2),
            ["viewer"],
            issuedAt: DateTimeOffset.UtcNow.AddSeconds(5));
        var accepted = await harness.Service.ExchangeAsync(Refresh(fresh), "binding", CancellationToken.None);
        Assert.True(accepted.Succeeded, accepted.ErrorDescription);
    }

    [UnitTest]
    public async Task Refresh_DeletedRegisteredClient_IsRefusedWithoutConsumingTheToken()
    {
        var clients = new InMemoryOAuthClientStore();
        var client = await PortalOAuthClientBindingTests.RegisterAsync(clients, grantTypes: ["authorization_code"]);
        var harness = CreateHarness(clients: clients);
        var refresh = await SeedRefreshForClientAsync(harness.Store, client.ClientId);

        var allowed = await harness.Service.ExchangeAsync(Refresh(refresh, client.ClientId), "binding", CancellationToken.None);
        Assert.True(allowed.Succeeded, allowed.ErrorDescription);

        await clients.DeleteAsync(client.Id, CancellationToken.None);
        var refused = await harness.Service.ExchangeAsync(Refresh(allowed.RefreshToken!, client.ClientId), "binding", CancellationToken.None);

        Assert.False(refused.Succeeded);
        Assert.Equal("invalid_grant", refused.Error);
        Assert.NotNull(await harness.Store.GetRefreshTokenAsync(allowed.RefreshToken!, CancellationToken.None));
    }

    [UnitTest]
    public async Task Refresh_RegisteredClientWithScopes_IsRefused()
    {
        var clients = new InMemoryOAuthClientStore();
        var client = await RegisterWithScopesAsync(clients, ["authorization_code", "refresh_token"]);
        var harness = CreateHarness(clients: clients);
        var refresh = await SeedRefreshForClientAsync(harness.Store, client.ClientId);

        var refused = await harness.Service.ExchangeAsync(Refresh(refresh, client.ClientId), "binding", CancellationToken.None);

        Assert.False(refused.Succeeded);
        Assert.Equal("unauthorized_client", refused.Error);
    }

    [UnitTest]
    public async Task CodeExchange_RegisteredClientWithScopes_IsRefused()
    {
        var clients = new InMemoryOAuthClientStore();
        await AssertCodeExchangeIsRefusedAsync(clients, await RegisterWithScopesAsync(clients, ["authorization_code"]));
    }

    [UnitTest]
    public async Task CodeExchange_RegisteredClientWithoutTheCodeGrant_IsRefused()
    {
        var clients = new InMemoryOAuthClientStore();
        await AssertCodeExchangeIsRefusedAsync(
            clients, await PortalOAuthClientBindingTests.RegisterAsync(clients, grantTypes: ["client_credentials"]));
    }

    private static async Task<OAuthClientRecord> RegisterWithScopesAsync(InMemoryOAuthClientStore clients, string[] grantTypes)
        => (await clients.CreateAsync(
            PortalOAuthClientBindingTests.Registration(grantTypes) with { AllowedScopes = ["features:read"] },
            CancellationToken.None)).Record;

    private static async Task AssertCodeExchangeIsRefusedAsync(InMemoryOAuthClientStore clients, OAuthClientRecord client)
    {
        var harness = CreateHarness(clients: clients);
        var code = await harness.Store.CreateAuthorizationCodeAsync(
            new PortalOAuthAuthorizationCode
            {
                ClientId = client.ClientId,
                RedirectUri = client.RedirectUris[0],
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                CodeChallenge = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(PkceVerifier))),
                CodeChallengeMethod = "S256",
                Principal = Principal(["viewer"], sourceExpiresAt: null),
            },
            CancellationToken.None);

        var result = await harness.Service.ExchangeAsync(
            new PortalOAuthTokenRequest("authorization_code", code, PkceVerifier, client.RedirectUris[0], client.ClientId, null, false),
            "binding",
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("unauthorized_client", result.Error);
    }

    [UnitTest]
    public async Task Refresh_WithServerSideIdpRefreshToken_ExtendsPastInitialIdTokenExpiryAndFailsClosedWhenDisabled()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var accountActive = true;
        var idpRefresher = CreateScriptedIdpRefresher(clock, () => accountActive);
        var harness = CreateIdpRefreshHarness(idpRefresher, clock);
        var code = await SeedIdpRefreshCodeAsync(harness.Store, clock.GetUtcNow());

        var initial = await harness.Service.ExchangeAsync(
            new PortalOAuthTokenRequest("authorization_code", code, PkceVerifier, "http://127.0.0.1:49152/callback", ClientId, null, true),
            "binding", CancellationToken.None);
        Assert.True(initial.Succeeded, initial.ErrorDescription);
        Assert.InRange(initial.ExpiresInSeconds, 3500, 3600);

        clock.Advance(TimeSpan.FromMinutes(61));
        var extended = await harness.Service.ExchangeAsync(Refresh(initial.RefreshToken!), "binding", CancellationToken.None);
        Assert.True(extended.Succeeded, extended.ErrorDescription);
        Assert.InRange(extended.ExpiresInSeconds, 3500, 3600);
        Assert.Equal("idp-refresh-initial", idpRefresher.LastRefreshToken);

        var rotatedRecord = await harness.Store.GetRefreshTokenAsync(extended.RefreshToken!, CancellationToken.None);
        Assert.Equal("idp-refresh-rotated", rotatedRecord!.IdpRefreshToken);
        Assert.Equal(clock.GetUtcNow().AddMinutes(60), rotatedRecord.Principal.Source!.ExpiresAt);

        accountActive = false;
        var disabled = await harness.Service.ExchangeAsync(Refresh(extended.RefreshToken!), "binding", CancellationToken.None);
        Assert.False(disabled.Succeeded);
        Assert.Equal("invalid_grant", disabled.Error);
        Assert.Null(await harness.Store.GetRefreshTokenAsync(extended.RefreshToken!, CancellationToken.None));
    }

    private static ScriptedIdpRefresher CreateScriptedIdpRefresher(MutableTimeProvider clock, Func<bool> isActive) => new(request =>
    {
        if (!isActive())
        {
            return PortalOAuthIdpRefreshResult.Rejected("invalid_grant", "User account is disabled.");
        }

        var refreshedPrincipal = new PortalOAuthPrincipal
        {
            PrincipalId = request.ExpectedPrincipal.PrincipalId,
            Username = request.ExpectedPrincipal.Username,
            DisplayName = request.ExpectedPrincipal.DisplayName,
            Roles = request.ExpectedPrincipal.Roles,
            RolesRequireClaimsMappingEntitlement = false,
            RolesWithoutClaimsMapping = request.ExpectedPrincipal.Roles,
            Source = new PortalCredentialSource(
                PortalCredentialSourceKind.FederatedToken,
                Reference: request.ExpectedPrincipal.Source?.Reference,
                ExpiresAt: clock.GetUtcNow().AddMinutes(60)),
        };
        return PortalOAuthIdpRefreshResult.Succeeded(refreshedPrincipal, "idp-refresh-rotated");
    });

    private static Task<string> SeedIdpRefreshCodeAsync(PortalOAuthStore store, DateTimeOffset now)
        => store.CreateAuthorizationCodeAsync(
            new PortalOAuthAuthorizationCode
            {
                ClientId = ClientId,
                RedirectUri = "http://127.0.0.1:49152/callback",
                CodeChallenge = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(PkceVerifier))),
                CodeChallengeMethod = "S256",
                ExpirationMinutes = 60,
                Principal = Principal(["viewer"], sourceExpiresAt: now.AddMinutes(60)),
                ProviderKey = "oidc",
                IdpRefreshToken = "idp-refresh-initial",
                ExpiresAt = now.AddMinutes(5),
            },
            CancellationToken.None);

    private static PortalOAuthTokenRequest Refresh(string refreshToken, string clientId = ClientId) => new(
        GrantType: "refresh_token",
        Code: null,
        CodeVerifier: null,
        RedirectUri: null,
        ClientId: clientId,
        RefreshToken: refreshToken,
        IncludeRefreshToken: true);

    private static async Task<string> SeedRefreshAsync(
        PortalOAuthStore store,
        DateTimeOffset expiresAt,
        string[] roles,
        DateTimeOffset? sourceExpiresAt = null,
        DateTimeOffset? issuedAt = null)
    {
        return await store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = ClientId,
                ClientType = PortalTokenClientType.Bearer,
                BindingValue = string.Empty,
                IssuedAt = issuedAt ?? DateTimeOffset.UtcNow,
                ExpiresAt = expiresAt,
                Principal = Principal(roles, sourceExpiresAt),
            },
            CancellationToken.None);
    }

    private static Task<string> SeedRefreshForClientAsync(PortalOAuthStore store, string clientId)
        => store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = clientId,
                ClientType = PortalTokenClientType.Bearer,
                BindingValue = string.Empty,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(2),
                Principal = Principal(["viewer"], sourceExpiresAt: null),
            },
            CancellationToken.None);

    private static PortalOAuthPrincipal Principal(string[] roles, DateTimeOffset? sourceExpiresAt) => new()
    {
        PrincipalId = "user@example.com",
        DisplayName = "Test User",
        Roles = roles,
        RolesRequireClaimsMappingEntitlement = false,
        RolesWithoutClaimsMapping = roles,
        Source = new PortalCredentialSource(
            PortalCredentialSourceKind.FederatedToken,
            Reference: "https://idp.example|subject-1",
            ExpiresAt: sourceExpiresAt),
    };

    private static Harness CreateIdpRefreshHarness(IPortalOAuthIdpRefresher idpRefresher, TimeProvider timeProvider)
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance, timeProvider);
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { RotateRefreshTokens = true },
            RequireHttps = false,
        });
        var services = new ServiceCollection();
        services.AddSingleton<IPortalTokenSourceValidator>(new PortalTokenSourceValidator(services.BuildServiceProvider(), timeProvider));
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services.BuildServiceProvider());
        var service = new PortalOAuthTokenService(
            issuer, store, new InMemoryAdminApiKeyStore(), new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(), new PortalJwtAccessTokenService(issuer, options),
            new ClientCredentialsFederationService(new NullHttpClientFactory(), options), options)
        {
            IdpRefresher = idpRefresher,
            TimeProvider = timeProvider,
        };
        return new Harness(service, store, issuer);
    }

    private static Harness CreateHarness(
        IPrincipalMembershipSource? membership = null,
        IOAuthClientStore? clients = null)
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { RotateRefreshTokens = true },
            RequireHttps = false,
        });
        var services = new ServiceCollection();
        services.AddSingleton<IPortalTokenSourceValidator>(new PortalTokenSourceValidator(services.BuildServiceProvider()));
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services.BuildServiceProvider());
        var service = new PortalOAuthTokenService(
            issuer,
            store,
            new InMemoryAdminApiKeyStore(),
            clients ?? new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(),
            new PortalJwtAccessTokenService(issuer, options),
            new ClientCredentialsFederationService(new NullHttpClientFactory(), options),
            options,
            membership);
        return new Harness(service, store, issuer);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class ScriptedIdpRefresher(Func<PortalOAuthIdpRefreshRequest, PortalOAuthIdpRefreshResult> handler)
        : IPortalOAuthIdpRefresher
    {
        public string? LastRefreshToken { get; private set; }

        public Task<PortalOAuthIdpRefreshResult> RefreshAsync(
            PortalOAuthIdpRefreshRequest request,
            CancellationToken cancellationToken)
        {
            LastRefreshToken = request.IdpRefreshToken;
            return Task.FromResult(handler(request));
        }
    }

    private sealed record Harness(PortalOAuthTokenService Service, PortalOAuthStore Store, PortalTokenIssuer Issuer);

    private sealed class ScriptedMembership(PrincipalMembership? membership = null, Exception? exception = null)
        : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(string principalId, CancellationToken cancellationToken = default)
            => ResolveMembershipAsync(principalId, issuer: null, cancellationToken);

        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            string? issuer,
            CancellationToken cancellationToken = default)
        {
            if (exception is not null)
            {
                return Task.FromException<PrincipalMembership?>(exception);
            }

            return Task.FromResult(membership);
        }
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
