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
        var defaultOptions = new OidcAuthenticationOptions
        {
            Enabled = true,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = privateAuthority,
                ClientId = "console-client",
            },
        };
        OidcProviderCatalog.TryResolveProvider(defaultOptions, "oidc", out var provider).Should().BeTrue();

        var defaultContext = CreatePolicyHttpContext("Production", defaultOptions);
        var defaultNetworkPolicy = AdminAuthEndpoints.ResolveDiscoveryNetworkPolicy(defaultContext);
        defaultNetworkPolicy.Should().Be(AdminAuthEndpoints.DiscoveryNetworkPolicy.PublicOnly);
        var defaultDiscoveryPolicy = AdminAuthEndpoints.BuildAuthorityDiscoveryPolicy(defaultContext, AdminAuthEndpoints.RedirectHttpsPolicy.RequireHttps);
        (await PortalOAuthBroker.IsValidDiscoveryEndpointAsync(
            $"{privateAuthority}/.well-known/openid-configuration",
            defaultDiscoveryPolicy,
            CancellationToken.None)).Should().BeFalse();

        var optedInOptions = new OidcAuthenticationOptions
        {
            Enabled = true,
            AllowPrivateNetworkAuthorities = true,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = privateAuthority,
                ClientId = "console-client",
            },
        };
        var optedInContext = CreatePolicyHttpContext("Production", optedInOptions);
        var optedInNetworkPolicy = AdminAuthEndpoints.ResolveDiscoveryNetworkPolicy(optedInContext);
        optedInNetworkPolicy.Should().Be(AdminAuthEndpoints.DiscoveryNetworkPolicy.AllowConfiguredAuthorityPrivate);
        var optedInDiscoveryPolicy = AdminAuthEndpoints.BuildAuthorityDiscoveryPolicy(optedInContext, AdminAuthEndpoints.RedirectHttpsPolicy.RequireHttps);
        (await PortalOAuthBroker.IsValidDiscoveryEndpointAsync(
            $"{privateAuthority}/.well-known/openid-configuration",
            optedInDiscoveryPolicy,
            CancellationToken.None)).Should().BeTrue();

        var sameOriginPolicy = AdminAuthEndpoints.BuildDiscoveryEndpointPolicy(
            $"{privateAuthority}/token",
            provider,
            new AdminAuthEndpoints.AdminDiscoveryPolicyOptions(optedInOptions, optedInNetworkPolicy));
        (sameOriginPolicy & DiscoveryEndpointPolicy.AllowPrivateNetworks).Should().Be(DiscoveryEndpointPolicy.AllowPrivateNetworks);

        var offOriginPolicy = AdminAuthEndpoints.BuildDiscoveryEndpointPolicy(
            "https://10.0.0.99/token",
            provider,
            new AdminAuthEndpoints.AdminDiscoveryPolicyOptions(optedInOptions, optedInNetworkPolicy));
        (offOriginPolicy & DiscoveryEndpointPolicy.AllowPrivateNetworks).Should().Be(DiscoveryEndpointPolicy.Strict);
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
            var authorizeResponse = await oidcClient.PostAsJsonAsync(
                "/api/v1/admin/auth/providers/oidc/authorize-url",
                new { });
            authorizeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var authorizeContent = await authorizeResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthAuthorizeUrlResponse);
            var authorizeParameters = QueryHelpers.ParseQuery(new Uri(authorizeContent!.AuthorizeUrl).Query);
            stubFactory.NonceOverride = authorizeParameters["nonce"].ToString();

            var tokenResponse = await oidcClient.PostAsJsonAsync(
                "/api/v1/admin/auth/providers/oidc/token",
                new
                {
                    grantType = "authorization_code",
                    code = "code-refresh-test",
                    state = authorizeParameters["state"].ToString(),
                });
            tokenResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

            var sessionCookie = ExtractSessionCookieValue(tokenResponse);
            sessionCookie.Should().NotBeNullOrWhiteSpace();
            await ExpireAdminSessionCredentialAsync(host.Services, sessionCookie!);

            // Active IdP account: session request transparently re-verifies via refresh_token and extends the session.
            var refreshedExpiry = DateTimeOffset.UtcNow.AddMinutes(60);
            stubFactory.RefreshIdTokenOverride = CreateIdToken(new IdTokenSpec { Expires = refreshedExpiry });
            var activeSessionResponse = await oidcClient.GetAsync("/api/v1/admin/auth/session");
            activeSessionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var activeSession = await activeSessionResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthSessionResponse);
            activeSession!.IsAuthenticated.Should().BeTrue();
            activeSession.ExpiresAt!.Value.Should().BeCloseTo(refreshedExpiry, TimeSpan.FromSeconds(5));
            stubFactory.LastTokenFormValues["grant_type"].Should().Be("refresh_token");

            // Disabled IdP account: once credential expires again, refresh is rejected and session terminates.
            await ExpireAdminSessionCredentialAsync(host.Services, sessionCookie!);
            stubFactory.RejectRefreshGrant = true;
            var disabledSessionResponse = await oidcClient.GetAsync("/api/v1/admin/auth/session");
            disabledSessionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var disabledSession = await disabledSessionResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthSessionResponse);
            disabledSession!.IsAuthenticated.Should().BeFalse();
        }
        finally
        {
            stubFactory.Reset();
        }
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
}
