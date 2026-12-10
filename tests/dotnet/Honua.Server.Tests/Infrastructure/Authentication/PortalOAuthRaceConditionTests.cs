// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class PortalOAuthRaceConditionTests
{
    // ─── authorization code TOCTOU ─────────────────────────────────────

    [UnitTest]
    public async Task ConsumeAuthorizationCodeAsync_ConcurrentConsumers_OnlyOneAcquires_Bh2022()
    {
        var store = CreateStore();
        var code = await store.CreateAuthorizationCodeAsync(
            new PortalOAuthAuthorizationCode
            {
                ClientId = "desktop-gsr-client",
                RedirectUri = "https://app.example.com/redirect",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            CancellationToken.None);

        // Fire both consume requests concurrently with the same code value.
        var t1 = store.ConsumeAuthorizationCodeAsync(code, CancellationToken.None);
        var t2 = store.ConsumeAuthorizationCodeAsync(code, CancellationToken.None);
        var results = await Task.WhenAll(t1, t2);

        var successes = results.Count(r => r is not null);
        successes.Should().Be(1,
            "RFC 6749 §4.1.2: an authorization code is single-use — exactly one concurrent " +
            "caller must acquire the record (BH2-022)");
    }

    [UnitTest]
    public async Task ConsumeAuthorizationCodeAsync_SecondCallAfterSuccess_ReturnsNull_Bh2022()
    {
        var store = CreateStore();
        var code = await store.CreateAuthorizationCodeAsync(
            new PortalOAuthAuthorizationCode
            {
                ClientId = "desktop-gsr-client",
                RedirectUri = "https://app.example.com/redirect",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            CancellationToken.None);

        var first = await store.ConsumeAuthorizationCodeAsync(code, CancellationToken.None);
        var second = await store.ConsumeAuthorizationCodeAsync(code, CancellationToken.None);

        first.Should().NotBeNull("the first consumer must succeed");
        second.Should().BeNull("the second consumer must receive null — the code was already consumed");
    }

    // ─── refresh-token rotation race ───────────────────────────────────

    [UnitTest]
    public async Task ConsumeRefreshTokenAsync_ConcurrentConsumers_OnlyOneAcquires_Bh2023()
    {
        var store = CreateStore();
        var tokenValue = await store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = "desktop-gsr-client",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
            },
            CancellationToken.None);

        var t1 = store.ConsumeRefreshTokenAsync(tokenValue, CancellationToken.None);
        var t2 = store.ConsumeRefreshTokenAsync(tokenValue, CancellationToken.None);
        var results = await Task.WhenAll(t1, t2);

        var successes = results.Count(r => r is not null);
        successes.Should().Be(1,
            "refresh-token rotation: only one concurrent redemption must succeed; " +
            "the second must receive null and return invalid_grant (BH2-023)");
    }

    [UnitTest]
    public async Task ExchangeRefreshTokenAsync_ConcurrentSecondConsumer_ReturnsInvalidGrant_Bh2023()
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var realIssuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var service = BuildService(store, realIssuer, rotateRefreshTokens: true);

        // Seed a refresh token directly in the store.
        var refreshValue = await store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = "desktop-gsr-client",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
            },
            CancellationToken.None);

        // Simulate the concurrent-consumer scenario: consume the token out from under
        // the service before the service's own ConsumeRefreshTokenAsync can act.
        var preConsumed = await store.ConsumeRefreshTokenAsync(refreshValue, CancellationToken.None);
        preConsumed.Should().NotBeNull("sanity: direct consume must succeed");

        // The service now tries to exchange the same (already consumed) token.
        var result = await service.ExchangeAsync(
            RefreshTokenRequest(refreshValue, "desktop-gsr-client"),
            requestBinding: "https://app.example.com",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_grant",
            "after the atomic consume slot is taken the service must return invalid_grant (BH2-023)");
    }

    // ─── refresh token destroyed when IssueAsync throws ────────────────

    [UnitTest]
    public async Task ExchangeRefreshTokenAsync_WhenIssueAsyncThrows_RefreshTokenIsRestored_Bh2024()
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);

        // Seed a refresh token directly in the store (bypass the full auth-code flow).
        var refreshValue = await store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = "desktop-gsr-client",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
            },
            CancellationToken.None);

        // Build a service whose token issuer throws on every IssueAsync call.
        var failingIssuer = Substitute.For<IPortalTokenIssuer>();
        failingIssuer
            .IssueAsync(Arg.Any<PortalTokenIssueRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PortalTokenIssuance>(
                new InvalidOperationException("Simulated transient infrastructure failure")));

        var service = BuildService(store, failingIssuer, rotateRefreshTokens: true);

        // The service atomically consumes the token and then calls IssueAsync which throws.
        var act = () => service.ExchangeAsync(
            RefreshTokenRequest(refreshValue, "desktop-gsr-client"),
            requestBinding: "https://app.example.com",
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "the transient IssueAsync failure must propagate to the caller");

        // After the failure the original refresh token must be restored in the store.
        var restored = await store.GetRefreshTokenAsync(refreshValue, CancellationToken.None);
        restored.Should().NotBeNull(
            "the refresh token must be restored after a transient IssueAsync failure " +
            "so the client can retry without re-authenticating (BH2-024)");
        restored!.Principal.PrincipalId.Should().Be("user@example.com");
        restored.ClientId.Should().Be("desktop-gsr-client");
    }

    [UnitTest]
    public async Task ExchangeRefreshTokenAsync_RetryAfterRestoration_Succeeds_Bh2024()
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);

        var refreshValue = await store.CreateRefreshTokenAsync(
            new PortalOAuthRefreshToken
            {
                ClientId = "desktop-gsr-client",
                Principal = TestPrincipal(),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
            },
            CancellationToken.None);

        // First attempt — IssueAsync throws.
        var failingIssuer = Substitute.For<IPortalTokenIssuer>();
        failingIssuer
            .IssueAsync(Arg.Any<PortalTokenIssueRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PortalTokenIssuance>(
                new InvalidOperationException("Transient failure")));

        var failingService = BuildService(store, failingIssuer, rotateRefreshTokens: true);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => failingService.ExchangeAsync(
                RefreshTokenRequest(refreshValue, "desktop-gsr-client"),
                "https://app.example.com", CancellationToken.None));

        // Second attempt — healthy issuer.
        var healthyIssuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var healthyService = BuildService(store, healthyIssuer, rotateRefreshTokens: true);

        var retryResult = await healthyService.ExchangeAsync(
            RefreshTokenRequest(refreshValue, "desktop-gsr-client"),
            requestBinding: "https://app.example.com",
            CancellationToken.None);

        retryResult.Succeeded.Should().BeTrue(
            "a retry after transient IssueAsync failure must succeed when the issuer recovers (BH2-024)");
        retryResult.AccessToken.Should().NotBeNullOrWhiteSpace();
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshToken_NativeBearerBinding_PersistsWithOrWithoutRotation(bool rotate)
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var service = BuildService(store, issuer, rotate);
        var token = await store.CreateRefreshTokenAsync(new PortalOAuthRefreshToken
        {
            ClientId = "native-client",
            Principal = TestPrincipal(),
            ClientType = PortalTokenClientType.Bearer,
            BindingValue = string.Empty,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        }, CancellationToken.None);

        for (var iteration = 0; iteration < 2; iteration++)
        {
            var result = await service.ExchangeAsync(RefreshTokenRequest(token, "native-client"),
                "https://server.example/", CancellationToken.None);
            result.Succeeded.Should().BeTrue();
            var validation = await issuer.ValidateAsync(result.AccessToken!, new PortalTokenBinding(null, null), CancellationToken.None);
            validation.Should().NotBeNull();
            if (rotate)
            {
                result.RefreshToken.Should().NotBe(token);
                token = result.RefreshToken!;
            }
        }
    }

    private static PortalOAuthStore CreateStore()
    {
        return new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
    }

    private static PortalOAuthTokenService BuildService(
        PortalOAuthStore store,
        IPortalTokenIssuer issuer,
        bool rotateRefreshTokens = true)
    {
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { RotateRefreshTokens = rotateRefreshTokens },
            RequireHttps = false,
        });
        var jwtService = new PortalJwtAccessTokenService(issuer, options);
        var federation = new ClientCredentialsFederationService(new NullHttpClientFactory(), options);
        return new PortalOAuthTokenService(
            issuer, store,
            new InMemoryAdminApiKeyStore(),
            new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(),
            jwtService, federation, options);
    }

    private static PortalOAuthTokenRequest RefreshTokenRequest(string refreshToken, string clientId)
        => new(
            GrantType: "refresh_token",
            Code: null,
            CodeVerifier: null,
            RedirectUri: null,
            ClientId: clientId,
            RefreshToken: refreshToken,
            IncludeRefreshToken: true);

    private static PortalOAuthPrincipal TestPrincipal()
        => new()
        {
            PrincipalId = "user@example.com",
            DisplayName = "Test User",
            TenantId = null,
            Roles = ["org_user"],
        };

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
