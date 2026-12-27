// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminAuthEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/auth/providers/{providerKey}/token")]
    public async Task RequestToken_WithExpiredIdTokenWithinClockSkew_IsRejectedWithoutCreatingSession()
    {
        await AssertRejectedTokenExchangeAsync((stub, nonce) =>
        {
            stub.IdTokenOverride = CreateIdToken(new IdTokenSpec
            {
                Name = "Expired Admin",
                Nonce = nonce,
                Expires = DateTimeOffset.UtcNow.AddSeconds(-30),
            });
        });
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("wrong-nonce")]
    [Endpoint("POST /api/v1/admin/auth/providers/{providerKey}/token")]
    public async Task RequestToken_WithMissingOrMismatchedNonce_IsRejected(string? tokenNonce)
    {
        await AssertRejectedTokenExchangeAsync((stub, _) =>
        {
            stub.IdTokenOverride = CreateIdToken(new IdTokenSpec
            {
                Name = "Nonce Mismatch Admin",
                Nonce = tokenNonce,
            });
        });
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/auth/providers/{providerKey}/token")]
    public async Task RequestToken_WithUntrustedDiscoveryIssuer_IsRejected()
    {
        await AssertRejectedTokenExchangeAsync((stub, nonce) =>
        {
            stub.IssuerOverride = "https://untrusted-issuer.example";
            stub.NonceOverride = nonce;
        });
    }

    [UnitTest]
    public void IsAllowedDiscoveryIssuer_MatchesConfiguredAuthorityAndValidIssuersOnly()
    {
        var oidcOptions = new OidcAuthenticationOptions
        {
            Enabled = true,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = "https://auth.example.com",
                ClientId = "generic-client-id",
            },
            TokenValidation = new TokenValidationOptions
            {
                ValidIssuers = ["https://alias.example.com"],
            },
        };
        OidcProviderCatalog.TryResolveProvider(oidcOptions, "oidc", out var provider).Should().BeTrue();

        AdminAuthEndpoints.IsAllowedDiscoveryIssuer("https://auth.example.com", provider, oidcOptions).Should().BeTrue();
        AdminAuthEndpoints.IsAllowedDiscoveryIssuer("https://auth.example.com/", provider, oidcOptions).Should().BeTrue();
        AdminAuthEndpoints.IsAllowedDiscoveryIssuer("https://alias.example.com", provider, oidcOptions).Should().BeFalse();
        AdminAuthEndpoints.IsAllowedDiscoveryIssuer("https://evil.example.com", provider, oidcOptions).Should().BeFalse();
    }

    [UnitTest]
    public void IsSameAuthorityOrigin_PermitsConfiguredAuthorityOriginAndRejectsOtherHostsOrPorts()
    {
        AdminAuthEndpoints.IsSameAuthorityOrigin(
            "https://lifecycle-identity:8443/token",
            "https://lifecycle-identity:8443").Should().BeTrue();
        AdminAuthEndpoints.IsSameAuthorityOrigin(
            "https://lifecycle-identity:9443/token",
            "https://lifecycle-identity:8443").Should().BeFalse();
        AdminAuthEndpoints.IsSameAuthorityOrigin(
            "http://lifecycle-identity:8443/token",
            "https://lifecycle-identity:8443").Should().BeFalse();
        AdminAuthEndpoints.IsSameAuthorityOrigin(
            "https://169.254.169.254/latest/meta-data",
            "https://lifecycle-identity:8443").Should().BeFalse();
    }

    [UnitTest]
    public async Task ProductionDiscoveryPolicy_RefusesPrivateAuthorityByDefault_AndAllowsConfiguredOriginWhenOptedIn()
    {
        const string privateAuthority = "https://127.0.0.1:8443";
        var defaultOptions = CreatePrivateAuthorityOptions(privateAuthority);
        OidcProviderCatalog.TryResolveProvider(defaultOptions, "oidc", out var provider).Should().BeTrue();

        var defaultContext = CreatePolicyHttpContext("Production", defaultOptions);
        AdminAuthEndpoints.ResolveDiscoveryNetworkPolicy(defaultContext)
            .Should().Be(AdminAuthEndpoints.DiscoveryNetworkPolicy.PublicOnly);
        (await IsDiscoveryAllowedAsync(defaultContext, privateAuthority)).Should().BeFalse();

        var optedInOptions = CreatePrivateAuthorityOptions(privateAuthority);
        optedInOptions.AllowPrivateNetworkAuthorities = true;
        var optedInContext = CreatePolicyHttpContext("Production", optedInOptions);
        var optedInNetworkPolicy = AdminAuthEndpoints.ResolveDiscoveryNetworkPolicy(optedInContext);
        optedInNetworkPolicy.Should().Be(AdminAuthEndpoints.DiscoveryNetworkPolicy.AllowConfiguredAuthorityPrivate);
        (await IsDiscoveryAllowedAsync(optedInContext, privateAuthority)).Should().BeTrue();

        var policyOptions = new AdminAuthEndpoints.AdminDiscoveryPolicyOptions(optedInOptions, optedInNetworkPolicy);
        var sameOriginPolicy = AdminAuthEndpoints.BuildDiscoveryEndpointPolicy($"{privateAuthority}/token", provider, policyOptions);
        var offOriginPolicy = AdminAuthEndpoints.BuildDiscoveryEndpointPolicy("https://10.0.0.99/token", provider, policyOptions);
        (sameOriginPolicy & DiscoveryEndpointPolicy.AllowPrivateNetworks).Should().Be(DiscoveryEndpointPolicy.AllowPrivateNetworks);
        (offOriginPolicy & DiscoveryEndpointPolicy.AllowPrivateNetworks).Should().Be(DiscoveryEndpointPolicy.Strict);
    }

    [UnitTheory]
    [InlineData("999999999999999")]
    [InlineData("-999999999999999")]
    public void ResolveSessionExpiration_WithOutOfRangeExpClaim_FailsClosedAsExpired(string exp)
    {
        var now = new DateTimeOffset(2026, 8, 4, 12, 0, 0, TimeSpan.Zero);
        var claims = new[] { new System.Security.Claims.Claim("exp", exp) };

        var resolved = AdminAuthEndpoints.ResolveSessionExpiration(300, claims, now);

        resolved.Should().Be(DateTimeOffset.MinValue);
        resolved.Should().BeBefore(now);
    }

    private static OidcAuthenticationOptions CreatePrivateAuthorityOptions(string authority) => new()
    {
        Enabled = true,
        Generic = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = authority,
            ClientId = "console-client",
        },
    };

    private static Task<bool> IsDiscoveryAllowedAsync(HttpContext context, string authority)
    {
        var policy = AdminAuthEndpoints.BuildAuthorityDiscoveryPolicy(context, AdminAuthEndpoints.RedirectHttpsPolicy.RequireHttps);
        return PortalOAuthBroker.IsValidDiscoveryEndpointAsync(
            $"{authority}/.well-known/openid-configuration",
            policy,
            CancellationToken.None);
    }

    private static DefaultHttpContext CreatePolicyHttpContext(string environmentName, OidcAuthenticationOptions oidcOptions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new PolicyStubHostEnvironment(environmentName));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(oidcOptions));
        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
    }

    private sealed class PolicyStubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Honua.Tests";

        public string ContentRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [IntegrationTheory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://login.example.com/logout")]
    [Endpoint("GET /api/v1/admin/auth/providers/{providerKey}/logout-url")]
    public async Task GetLogoutUrl_WithUnsafeDiscoveryLogoutEndpoint_ReturnsNullLogoutUrl(string unsafeEndpoint)
    {
        using var stubFactory = new StubHttpClientFactory(
            "https://auth.example.com/.well-known/openid-configuration",
            new StubOidcEndpoints(
                "https://auth.example.com/authorize",
                "https://auth.example.com/token",
                unsafeEndpoint));
        var oidcFixture = CreateGenericOidcFixture(stubFactory)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Public:BaseUrl", "https://public.example.com/honua");
            });
        try
        {
            await oidcFixture.InitializeAsync();
            var response = await oidcFixture.CreateClient().GetAsync(
                "/api/v1/admin/auth/providers/oidc/logout-url");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthLogoutUrlResponse);
            content.Should().NotBeNull();
            content!.LogoutUrl.Should().BeNull();
        }
        finally
        {
            await oidcFixture.DisposeAsync();
        }
    }

    private async Task AssertRejectedTokenExchangeAsync(Action<StubHttpClientFactory, string> configureStub)
    {
        var host = await _baseHost.GetGenericOidcHostAsync();
        var stubFactory = host.Stub!;

        try
        {
            using var oidcClient = host.CreateBrowser();
            var authorizeResponse = await oidcClient.PostAsJsonAsync(
                "/api/v1/admin/auth/providers/oidc/authorize-url",
                new { });
            var authorizeContent = await authorizeResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthAuthorizeUrlResponse);
            var authorizeParameters = QueryHelpers.ParseQuery(new Uri(authorizeContent!.AuthorizeUrl).Query);
            configureStub(stubFactory, authorizeParameters["nonce"].ToString());

            var tokenResponse = await oidcClient.PostAsJsonAsync(
                "/api/v1/admin/auth/providers/oidc/token",
                new
                {
                    grantType = "authorization_code",
                    code = "code-123",
                    state = authorizeParameters["state"].ToString()
                });

            tokenResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var sessionResponse = await oidcClient.GetAsync("/api/v1/admin/auth/session");
            var session = await sessionResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthSessionResponse);
            session!.IsAuthenticated.Should().BeFalse();
        }
        finally
        {
            stubFactory.Reset();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/auth/session")]
    public async Task AdminOidcSession_RefreshesWithIdpAfterIdTokenExpiry_AndEndsWhenAccountIsDisabled()
    {
        var host = await _baseHost.GetGenericOidcHostAsync();
        var stubFactory = host.Stub!;

        try
        {
            using var oidcClient = host.CreateBrowser();
            var sessionCookie = await SignInAndGetSessionCookieAsync(oidcClient, stubFactory);
            await ExpireAdminSessionCredentialAsync(host.Fixture.Services, sessionCookie);

            var refreshedExpiry = DateTimeOffset.UtcNow.AddMinutes(60);
            stubFactory.RefreshIdTokenOverride = CreateIdToken(new IdTokenSpec { Expires = refreshedExpiry });
            var activeSession = await FetchAdminSessionAsync(oidcClient);
            activeSession.IsAuthenticated.Should().BeTrue();
            activeSession.ExpiresAt!.Value.Should().BeCloseTo(refreshedExpiry, TimeSpan.FromSeconds(5));
            stubFactory.LastTokenFormValues["grant_type"].Should().Be("refresh_token");

            await ExpireAdminSessionCredentialAsync(host.Fixture.Services, sessionCookie);
            stubFactory.RefreshGrantRefusal = HttpStatusCode.BadRequest;
            var disabledSession = await FetchAdminSessionAsync(oidcClient);
            disabledSession.IsAuthenticated.Should().BeFalse();
        }
        finally
        {
            stubFactory.Reset();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/auth/session")]
    [Endpoint("GET /api/v1/admin/config")]
    [Endpoint("GET /api/v1/admin/auth/config")]
    public async Task AdminOidcSession_WhenTheIdpIsUnavailable_IsKeptAndResumesOnRecovery()
    {
        var host = await _baseHost.GetGenericOidcHostAsync();
        var stubFactory = host.Stub!;

        try
        {
            using var oidcClient = host.CreateBrowser();
            var sessionCookie = await SignInAndGetSessionCookieAsync(oidcClient, stubFactory);
            await ExpireAdminSessionCredentialAsync(host.Fixture.Services, sessionCookie);
            stubFactory.RefreshGrantRefusal = HttpStatusCode.BadGateway;

            using var session = await oidcClient.GetAsync("/api/v1/admin/auth/session");
            session.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            session.Headers.RetryAfter.Should().NotBeNull();
            session.Headers.Contains("Set-Cookie").Should().BeFalse("the session cookie is still valid");
            using var admin = await oidcClient.GetAsync("/api/v1/admin/config");
            admin.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            using var anonymous = await oidcClient.GetAsync("/api/v1/admin/auth/config");
            anonymous.StatusCode.Should().Be(HttpStatusCode.OK, "signing in another way must stay possible");

            stubFactory.RefreshGrantRefusal = null;
            stubFactory.RefreshIdTokenOverride = CreateIdToken(new IdTokenSpec { Expires = DateTimeOffset.UtcNow.AddMinutes(60) });
            (await FetchAdminSessionAsync(oidcClient)).IsAuthenticated.Should().BeTrue();
        }
        finally
        {
            stubFactory.Reset();
        }
    }

    private static async Task<string> SignInAndGetSessionCookieAsync(HttpClient oidcClient, StubHttpClientFactory stubFactory)
    {
        var authorizeResponse = await oidcClient.PostAsJsonAsync("/api/v1/admin/auth/providers/oidc/authorize-url", new { });
        authorizeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var authorizeContent = await authorizeResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthAuthorizeUrlResponse);
        var authorizeParameters = QueryHelpers.ParseQuery(new Uri(authorizeContent!.AuthorizeUrl).Query);
        stubFactory.NonceOverride = authorizeParameters["nonce"].ToString();

        var tokenResponse = await oidcClient.PostAsJsonAsync(
            "/api/v1/admin/auth/providers/oidc/token",
            new { grantType = "authorization_code", code = "code-refresh-test", state = authorizeParameters["state"].ToString() });
        tokenResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var sessionCookie = ExtractSessionCookieValue(tokenResponse);
        sessionCookie.Should().NotBeNullOrWhiteSpace();
        return sessionCookie!;
    }

    private static async Task<AdminAuthSessionResponse> FetchAdminSessionAsync(HttpClient oidcClient)
    {
        var response = await oidcClient.GetAsync("/api/v1/admin/auth/session");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await response.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthSessionResponse);
        session.Should().NotBeNull();
        return session!;
    }

    private static async Task ExpireAdminSessionCredentialAsync(IServiceProvider services, string sessionId)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        var stored = await store.GetAuthenticatedSessionAsync(sessionId, CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.RefreshToken.Should().Be("refresh-token");
        await store.UpdateAuthenticatedSessionAsync(
            sessionId,
            new AdminAuthAuthenticatedSession
            {
                Origin = stored.Origin,
                ProviderKey = stored.ProviderKey,
                AccessToken = stored.AccessToken,
                IdToken = stored.IdToken,
                RefreshToken = stored.RefreshToken,
                CredentialExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                Claims = stored.Claims,
                ExpiresAt = stored.ExpiresAt,
            },
            CancellationToken.None);
    }

    private static string? ExtractSessionCookieValue(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return null;
        }

        const string prefix = AdminAuthSessionStore.AuthSessionCookieName + "=";
        foreach (var cookie in cookies)
        {
            if (cookie.StartsWith(prefix, StringComparison.Ordinal))
            {
                var end = cookie.IndexOf(';', prefix.Length);
                return end > prefix.Length ? cookie[prefix.Length..end] : cookie[prefix.Length..];
            }
        }

        return null;
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/auth/bearer")]
    public async Task IssueOperatorBearer_WithExplicitCredentialAlongsideRevokedSessionCookie_ReturnsUnauthorized()
    {
        var host = await _baseHost.GetOperatorBearerHostAsync();
        var liveSessionId = await CreateAuthenticatedSessionAsync(host.Fixture);
        var liveBearer = await MintBearerFromSessionAsync(host, liveSessionId);

        const string revokedSub = "revoked-scheme-confusion-admin";
        var revokedSessionId = await CreateAndRevokeSessionAsync(host.Fixture.Services, revokedSub);

        using var confusedClient = host.CreateBrowser(client =>
        {
            client.DefaultRequestHeaders.Add("Cookie", $"{AdminAuthSessionStore.AuthSessionCookieName}={revokedSessionId}");
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", liveBearer);
        });
        confusedClient.BaseAddress = new Uri("https://localhost");
        await BrowserCsrf.SetHeaderAsync(confusedClient);

        var response = await confusedClient.PostAsync("/api/v1/admin/auth/bearer", content: null);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> MintBearerFromSessionAsync(SharedHostEntry host, string sessionId)
    {
        using var client = host.CreateBrowser(c =>
            c.DefaultRequestHeaders.Add("Cookie", $"{AdminAuthSessionStore.AuthSessionCookieName}={sessionId}"));
        client.BaseAddress = new Uri("https://localhost");
        await BrowserCsrf.SetHeaderAsync(client);
        var response = await client.PostAsync("/api/v1/admin/auth/bearer", content: null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminOperatorBearerResponse);
        return payload!.AccessToken;
    }

    private static async Task<string> CreateAndRevokeSessionAsync(IServiceProvider services, string subject)
    {
        await using var scope = services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        var oauthStore = scope.ServiceProvider.GetRequiredService<PortalOAuthStore>();
        var sessionId = await sessions.CreateAuthenticatedSessionAsync(
            "oidc",
            "access-token",
            "id-token",
            [
                new AdminAuthSessionClaim { Type = "iss", Value = "https://issuer.example.com" },
                new AdminAuthSessionClaim { Type = System.Security.Claims.ClaimTypes.NameIdentifier, Value = subject },
                new AdminAuthSessionClaim { Type = System.Security.Claims.ClaimTypes.Role, Value = "admin" }
            ],
            DateTimeOffset.UtcNow.AddMinutes(10),
            CancellationToken.None);
        await oauthStore.RevokePrincipalAsync(subject, CancellationToken.None);
        return sessionId;
    }
}
