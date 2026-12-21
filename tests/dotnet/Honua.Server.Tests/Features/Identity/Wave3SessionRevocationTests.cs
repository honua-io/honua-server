// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class Wave3SessionRevocationTests
{
    private const string IssuerA = "http://127.0.0.1:49991";
    private const string SubjectId = "rebound-or-deleted-user";
    private const string ClientId = "honua-wave3-client";

    [UnitTest]
    public async Task AdminSessionHandler_AfterPrincipalRevoked_ReturnsNoResult()
    {
        var tokenStore = new InMemorySecurityTokenStore();
        var sessionStore = new AdminAuthSessionStore(tokenStore, NullLogger<AdminAuthSessionStore>.Instance);
        var oauthStore = new PortalOAuthStore(tokenStore, NullLogger<PortalOAuthStore>.Instance);
        var sessionId = await sessionStore.CreateAuthenticatedSessionAsync(
            "oidc",
            "access-token",
            idToken: null,
            [new AdminAuthSessionClaim { Type = "iss", Value = IssuerA }, new AdminAuthSessionClaim { Type = "sub", Value = SubjectId }],
            DateTimeOffset.UtcNow.AddMinutes(30),
            CancellationToken.None);
        await oauthStore.RevokePrincipalAsync($"{IssuerA}|{SubjectId}", CancellationToken.None);

        var result = await AuthenticateSessionCookieAsync(sessionStore, oauthStore, sessionId);

        Assert.False(result.Succeeded);
    }

    [UnitTest]
    public async Task OperatorBearerHandler_AfterPrincipalRevoked_FailsAuthentication()
    {
        var tokenStore = new InMemorySecurityTokenStore();
        var sessionStore = new AdminAuthSessionStore(tokenStore, NullLogger<AdminAuthSessionStore>.Instance);
        var oauthStore = new PortalOAuthStore(tokenStore, NullLogger<PortalOAuthStore>.Instance);
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
        AdminAuthSessionClaim[] claims =
        [
            new AdminAuthSessionClaim { Type = "iss", Value = IssuerA },
            new AdminAuthSessionClaim { Type = "sub", Value = SubjectId },
        ];
        var sessionId = await sessionStore.CreateAuthenticatedSessionAsync(
            "oidc", "access-token", idToken: null, claims, expiresAt, CancellationToken.None);
        var binding = await sessionStore.BindOperatorBearerAsync(sessionId, expiresAt, CancellationToken.None);
        var bearerService = new OperatorBearerTokenService(Options.Create(new OperatorBearerOptions
        {
            Enabled = true,
            SigningKey = "0123456789abcdef0123456789abcdef",
            Issuer = "https://honua.example.com/operator",
            Audience = "honua-api",
        }));
        var issued = bearerService.Issue(claims, expiresAt, new OperatorBearerBinding(Session: binding))!;
        await oauthStore.RevokePrincipalAsync($"{IssuerA}|{SubjectId}", CancellationToken.None);

        var result = await AuthenticateOperatorBearerAsync(new OperatorBearerAuthRequest
        {
            BearerService = bearerService,
            SessionStore = sessionStore,
            OAuthStore = oauthStore,
            Token = issued.Token,
        });

        Assert.False(result.Succeeded);
    }

    [UnitTest]
    public async Task AdminOidcSessionRefresher_PostRevocationLogin_PreservesIssuedAtAcrossRefresh()
    {
        const string issuer = "https://idp.wave3.example.test";
        using var rsa = RSA.Create(2048);
        var rsaKey = new RsaSecurityKey(rsa) { KeyId = "wave3-key" };
        var now = DateTimeOffset.UtcNow;
        var tokenStore = new InMemorySecurityTokenStore();
        var sessionStore = new AdminAuthSessionStore(tokenStore, NullLogger<AdminAuthSessionStore>.Instance);
        var oauthStore = new PortalOAuthStore(tokenStore, NullLogger<PortalOAuthStore>.Instance);
        await oauthStore.RevokePrincipalAsync($"{issuer}|alice", CancellationToken.None);
        var session = CreateExpiredSession(issuer, now);
        var sessionId = await sessionStore.CreateAuthenticatedSessionAsync(session, CancellationToken.None);
        using var oidcHandler = new StubOidcHandler(rsaKey, issuer, now);
        var refresher = CreateRefresher(sessionStore, issuer, oidcHandler);
        await using var requestServices = CreateRequestServices();
        var httpContext = new DefaultHttpContext { RequestServices = requestServices };

        var refreshed = await refresher.TryRefreshAsync(
            new AdminOidcSessionRefreshRequest(httpContext, sessionId, session), CancellationToken.None);
        var authResult = await AuthenticateSessionCookieAsync(sessionStore, oauthStore, sessionId);

        Assert.NotNull(refreshed);
        Assert.Equal(session.IssuedAt, refreshed!.IssuedAt);
        Assert.True(authResult.Succeeded);
    }

    [UnitTest]
    public async Task AdminOidcSessionRefresher_ConcurrentRefreshOnTwoNodes_UsesTheRefreshTokenOnce()
    {
        const string issuer = "https://idp.two-nodes.example.test";
        using var rsa = RSA.Create(2048);
        var rsaKey = new RsaSecurityKey(rsa) { KeyId = "two-nodes-key" };
        var now = DateTimeOffset.UtcNow;
        var tokenStore = new InMemorySecurityTokenStore();
        var sessionStore = new AdminAuthSessionStore(tokenStore, NullLogger<AdminAuthSessionStore>.Instance);
        var session = CreateExpiredSession(issuer, now);
        var sessionId = await sessionStore.CreateAuthenticatedSessionAsync(session, CancellationToken.None);
        using var oidcHandler = new StubOidcHandler(rsaKey, issuer, now) { GrantDelay = TimeSpan.FromMilliseconds(300) };
        var leases = new InMemoryLeaseStore();
        AdminOidcSessionRefresher CreateNode()
            => new(sessionStore, CreateOidcOptions(issuer), CreateHttpClientFactory(oidcHandler), leases);
        var nodes = new[] { CreateNode(), CreateNode() };
        await using var requestServices = CreateRequestServices();

        var refreshed = await Task.WhenAll(nodes.Select(node => node.TryRefreshAsync(
            new AdminOidcSessionRefreshRequest(
                new DefaultHttpContext { RequestServices = requestServices }, sessionId, session),
            CancellationToken.None)));

        Assert.All(refreshed, result => Assert.Equal("refresh-2", result?.RefreshToken));
        Assert.Equal(1, oidcHandler.GrantCount);
    }

    private static AdminAuthAuthenticatedSession CreateExpiredSession(string issuer, DateTimeOffset now) => new()
    {
        Origin = AdminAuthSessionOrigin.InteractiveOidc,
        ProviderKey = "generic",
        AccessToken = "access-1",
        IdToken = "id-1",
        RefreshToken = "refresh-1",
        IssuedAt = now.AddSeconds(5),
        CredentialExpiresAt = now.AddMinutes(-1),
        Claims =
        [
            new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = "alice" },
            new AdminAuthSessionClaim { Type = JwtRegisteredClaimNames.Iss, Value = issuer },
            new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = "admin" },
        ],
        ExpiresAt = now.AddHours(1),
    };

    private static AdminOidcSessionRefresher CreateRefresher(
        AdminAuthSessionStore sessionStore, string issuer, HttpMessageHandler handler)
        => new(sessionStore, CreateOidcOptions(issuer), CreateHttpClientFactory(handler));

    private static IOptions<OidcAuthenticationOptions> CreateOidcOptions(string issuer)
        => Options.Create(new OidcAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = true,
            Generic = new GenericOidcProviderOptions { Enabled = true, Authority = issuer, ClientId = ClientId },
            TokenValidation = new TokenValidationOptions
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
            },
        });

    private static IHttpClientFactory CreateHttpClientFactory(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        return factory;
    }

    private static ServiceProvider CreateRequestServices()
    {
        var hostEnvironment = Substitute.For<IHostEnvironment>();
        hostEnvironment.EnvironmentName.Returns("Test");
        return new ServiceCollection().AddLogging().AddSingleton(hostEnvironment).BuildServiceProvider();
    }

    private static async Task<AuthenticateResult> AuthenticateSessionCookieAsync(
        AdminAuthSessionStore sessionStore,
        PortalOAuthStore oauthStore,
        string sessionId)
    {
        var services = new ServiceCollection()
            .AddSingleton(sessionStore)
            .AddSingleton(oauthStore)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.Cookie = $"{AdminAuthSessionStore.AuthSessionCookieName}={sessionId}";
        var handler = new AdminAuthSessionAuthenticationHandler(
            CreateSchemeOptionsMonitor(), NullLoggerFactory.Instance, UrlEncoder.Default, sessionStore);
        await handler.InitializeAsync(
            new AuthenticationScheme(OidcAuthenticationExtensions.AdminSessionScheme, null, typeof(AdminAuthSessionAuthenticationHandler)),
            http);
        return await handler.AuthenticateAsync();
    }

    private static async Task<AuthenticateResult> AuthenticateOperatorBearerAsync(OperatorBearerAuthRequest request)
    {
        var services = new ServiceCollection()
            .AddSingleton(request.SessionStore)
            .AddSingleton(request.OAuthStore)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.Authorization = $"Bearer {request.Token}";
        var handler = new OperatorBearerAuthenticationHandler(
            CreateSchemeOptionsMonitor(), NullLoggerFactory.Instance, UrlEncoder.Default, request.BearerService);
        await handler.InitializeAsync(
            new AuthenticationScheme(OidcAuthenticationExtensions.OperatorBearerScheme, null, typeof(OperatorBearerAuthenticationHandler)),
            http);
        return await handler.AuthenticateAsync();
    }

    private static IOptionsMonitor<AuthenticationSchemeOptions> CreateSchemeOptionsMonitor()
    {
        var monitor = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        monitor.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
        monitor.CurrentValue.Returns(new AuthenticationSchemeOptions());
        return monitor;
    }

    private sealed record OperatorBearerAuthRequest
    {
        public required OperatorBearerTokenService BearerService { get; init; }

        public required AdminAuthSessionStore SessionStore { get; init; }

        public required PortalOAuthStore OAuthStore { get; init; }

        public required string Token { get; init; }
    }

    private sealed class StubOidcHandler(RsaSecurityKey rsaKey, string issuer, DateTimeOffset now) : HttpMessageHandler
    {
        private int _grantCount;

        public TimeSpan GrantDelay { get; init; }

        public int GrantCount => _grantCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                return JsonResponse(new { issuer, token_endpoint = $"{issuer}/token", jwks_uri = $"{issuer}/jwks" });
            }

            if (path.EndsWith("/jwks", StringComparison.Ordinal))
            {
                var p = rsaKey.Rsa.ExportParameters(includePrivateParameters: false);
                var key = new { kty = "RSA", kid = rsaKey.KeyId, use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus!), e = Base64UrlEncoder.Encode(p.Exponent!) };
                return JsonResponse(new { keys = new[] { key } });
            }

            // A rotating refresh token is accepted once.
            if (Interlocked.Increment(ref _grantCount) > 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            await Task.Delay(GrantDelay, cancellationToken);
            return JsonResponse(new
            {
                access_token = "access-2",
                id_token = MintIdToken(rsaKey, issuer, now.AddMinutes(30)),
                refresh_token = "refresh-2",
                expires_in = 1800,
            });
        }

        private static string MintIdToken(RsaSecurityKey key, string issuer, DateTimeOffset expiresAt)
        {
            var handler = new JwtSecurityTokenHandler();
            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: ClientId,
                claims: [new Claim(JwtRegisteredClaimNames.Sub, "alice"), new Claim(ClaimTypes.Role, "admin")],
                notBefore: expiresAt.AddMinutes(-35).UtcDateTime,
                expires: expiresAt.UtcDateTime,
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            return handler.WriteToken(token);
        }

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
            };
    }
}
