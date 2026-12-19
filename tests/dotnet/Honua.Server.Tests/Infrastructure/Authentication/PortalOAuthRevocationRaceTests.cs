// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class PortalOAuthRevocationRaceTests
{
    private const string ClientId = "revocation-race-client";

    [UnitTest]
    public async Task RotatingIdpRefresh_RevokedWhileIdpCallInFlight_RejectsAndMintsNoTokens()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = CreateHarness(clock, new HarnessOptions(RefreshMode.Rotating, IdpRefresher: new GatedIdpRefresher(entered, release)));
        var refresh = await SeedIdpRefreshAsync(harness.Store, clock.GetUtcNow());

        var exchangeTask = harness.Service.ExchangeAsync(RefreshRequest(refresh), "binding", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Store.RevokePrincipalAsync("user@example.com", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        release.SetResult();

        var result = await exchangeTask;

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
    }

    [UnitTest]
    public async Task NonRotatingIdpRefresh_RevokedWhileIdpCallInFlight_RejectsAndMintsNoAccessToken()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = CreateHarness(clock, new HarnessOptions(RefreshMode.NonRotating, IdpRefresher: new GatedIdpRefresher(entered, release)));
        var refresh = await SeedIdpRefreshAsync(harness.Store, clock.GetUtcNow());

        var exchangeTask = harness.Service.ExchangeAsync(RefreshRequest(refresh), "binding", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Store.RevokePrincipalAsync("user@example.com", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        release.SetResult();

        var result = await exchangeTask;

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
        Assert.Null(result.AccessToken);
    }

    [UnitTest]
    public async Task RotatingMembershipRefresh_RevokedWhileMembershipCheckInFlight_RejectsAndMintsNoTokens()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = CreateHarness(clock, new HarnessOptions(RefreshMode.Rotating, Membership: new GatedMembership(entered, release)));
        var refresh = await SeedLocalRefreshAsync(harness.Store, clock.GetUtcNow());

        var exchangeTask = harness.Service.ExchangeAsync(RefreshRequest(refresh), "binding", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Store.RevokePrincipalAsync("user@example.com", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        release.SetResult();

        var result = await exchangeTask;

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
    }

    [UnitTest]
    public async Task NonRotatingMembershipRefresh_RevokedWhileMembershipCheckInFlight_RejectsAndMintsNoAccessToken()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = CreateHarness(clock, new HarnessOptions(RefreshMode.NonRotating, Membership: new GatedMembership(entered, release)));
        var refresh = await SeedLocalRefreshAsync(harness.Store, clock.GetUtcNow());

        var exchangeTask = harness.Service.ExchangeAsync(RefreshRequest(refresh), "binding", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Store.RevokePrincipalAsync("user@example.com", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        release.SetResult();

        var result = await exchangeTask;

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
        Assert.Null(result.AccessToken);
    }

    private static PortalOAuthTokenRequest RefreshRequest(string refreshToken)
        => new("refresh_token", null, null, null, ClientId, refreshToken, IncludeRefreshToken: true);

    private static Task<string> SeedIdpRefreshAsync(PortalOAuthStore store, DateTimeOffset now)
        => store.CreateRefreshTokenAsync(new PortalOAuthRefreshToken
        {
            ClientId = ClientId,
            ClientType = PortalTokenClientType.Bearer,
            BindingValue = string.Empty,
            IssuedAt = now,
            ExpiresAt = now.AddDays(2),
            ProviderKey = "idp-a",
            IdpRefreshToken = "idp-rt-1",
            Principal = CreatePrincipal(),
        }, CancellationToken.None);

    private static Task<string> SeedLocalRefreshAsync(PortalOAuthStore store, DateTimeOffset now)
        => store.CreateRefreshTokenAsync(new PortalOAuthRefreshToken
        {
            ClientId = ClientId,
            ClientType = PortalTokenClientType.Bearer,
            BindingValue = string.Empty,
            IssuedAt = now,
            ExpiresAt = now.AddDays(2),
            Principal = CreatePrincipal(),
        }, CancellationToken.None);

    private static PortalOAuthPrincipal CreatePrincipal() => new()
    {
        PrincipalId = "user@example.com",
        DisplayName = "Test User",
        Roles = ["viewer"],
        RolesRequireClaimsMappingEntitlement = false,
        RolesWithoutClaimsMapping = ["viewer"],
        Source = new PortalCredentialSource(
            PortalCredentialSourceKind.FederatedToken,
            Reference: "https://idp.example|subject-1"),
    };

    private static Harness CreateHarness(MutableClock clock, HarnessOptions harnessOptions)
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(clock), NullLogger<PortalOAuthStore>.Instance, clock);
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { RotateRefreshTokens = harnessOptions.Mode == RefreshMode.Rotating },
            RequireHttps = false,
        });
        var services = new ServiceCollection();
        services.AddSingleton<IPortalTokenSourceValidator>(new PortalTokenSourceValidator(services.BuildServiceProvider(), clock));
        var issuer = new PortalTokenIssuer(
            new InMemorySecurityTokenStore(clock),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services.BuildServiceProvider());
        var service = new PortalOAuthTokenService(
            issuer,
            store,
            new InMemoryAdminApiKeyStore(clock),
            new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(),
            new PortalJwtAccessTokenService(issuer, options),
            new ClientCredentialsFederationService(new NullHttpClientFactory(), options),
            options,
            harnessOptions.Membership)
        {
            IdpRefresher = harnessOptions.IdpRefresher,
            TimeProvider = clock,
        };
        return new Harness(service, store);
    }

    private enum RefreshMode
    {
        NonRotating,
        Rotating,
    }

    private sealed record HarnessOptions(
        RefreshMode Mode,
        IPortalOAuthIdpRefresher? IdpRefresher = null,
        IPrincipalMembershipSource? Membership = null);

    private sealed record Harness(PortalOAuthTokenService Service, PortalOAuthStore Store);

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class GatedIdpRefresher(TaskCompletionSource entered, TaskCompletionSource release)
        : IPortalOAuthIdpRefresher
    {
        public async Task<PortalOAuthIdpRefreshResult> RefreshAsync(
            PortalOAuthIdpRefreshRequest request,
            CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return PortalOAuthIdpRefreshResult.Succeeded(request.ExpectedPrincipal, "idp-rt-2");
        }
    }

    private sealed class GatedMembership(TaskCompletionSource entered, TaskCompletionSource release)
        : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(string principalId, CancellationToken cancellationToken = default)
            => ResolveMembershipAsync(principalId, issuer: null, cancellationToken);

        public async Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            string? issuer,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new PrincipalMembership(IsActive: true, ["viewer"]);
        }
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
