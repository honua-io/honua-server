// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class Wave3OAuthSecurityTests
{
    private const string ProviderAAuthority = "http://127.0.0.1:49991";
    private const string PkceVerifier = "wave3-pkce-verifier-value-0123456789abcdefghijklmnopqrstuvwxyz";
    private const string ClientId = "honua-wave3-client";
    private const string RedirectUri = "http://127.0.0.1:49152/callback";

    [UnitTest]
    public async Task BeginAuthorizeAsync_ExplicitUnknownProvider_ReturnsNull()
    {
        using var tracker = new RecordingHttpHandler();
        var broker = CreateMultiProviderBroker(tracker);
        var request = new PortalOAuthAuthorizeRequest(
            ClientId, RedirectUri, "state-1", ComputeS256(PkceVerifier), "S256", "removed-idp", 60);

        var url = await broker.BeginAuthorizeAsync(request, path => "https://honua.example.com" + path, CancellationToken.None);

        Assert.Null(url);
        Assert.Empty(tracker.RequestedUris);
    }

    [UnitTest]
    public async Task CompleteCallbackAsync_RemovedProvider_DoesNotSendCodeToFallbackProvider()
    {
        using var tracker = new RecordingHttpHandler();
        var store = CreateOAuthStore();
        var broker = CreateMultiProviderBroker(tracker, store);
        var session = new PortalOAuthBrokerSession
        {
            ProviderKey = "removed-idp",
            ClientId = ClientId,
            RedirectUri = RedirectUri,
            ClientState = "client-state",
            IdpState = "idp-state",
            IdpCodeVerifier = "idp-verifier",
            IdpNonce = "idp-nonce",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        var sessionId = await store.CreateBrokerSessionAsync(session, CancellationToken.None);

        var result = await broker.CompleteCallbackAsync(
            $"idp-state.{sessionId}", "provider-b-code", path => "https://honua.example.com" + path, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(tracker.RequestedUris);
    }

    [UnitTest]
    public async Task RefreshAsync_RemovedProvider_DoesNotSendRefreshTokenToFallbackProvider()
    {
        using var tracker = new RecordingHttpHandler();
        var broker = CreateMultiProviderBroker(tracker);
        var principal = new PortalOAuthPrincipal
        {
            PrincipalId = "user-1",
            Username = "user-1",
            Roles = ["viewer"],
            RolesWithoutClaimsMapping = ["viewer"],
        };
        var request = new PortalOAuthIdpRefreshRequest("removed-idp", "provider-b-refresh-token", principal);

        var result = await broker.RefreshAsync(request, CancellationToken.None);

        Assert.Equal(PortalOAuthIdpRefreshStatus.Rejected, result.Status);
        Assert.Empty(tracker.RequestedUris);
    }

    [UnitTest]
    public async Task TokenExchange_PlainCodeChallengeMethod_IsRejected()
    {
        var store = CreateOAuthStore();
        var service = CreateOAuthTokenService(store);
        var code = await store.CreateAuthorizationCodeAsync(new PortalOAuthAuthorizationCode
        {
            ClientId = ClientId,
            RedirectUri = RedirectUri,
            CodeChallenge = PkceVerifier,
            CodeChallengeMethod = "plain",
            Principal = new PortalOAuthPrincipal
            {
                PrincipalId = "user-1",
                Username = "user-1",
                Roles = ["viewer"],
                RolesWithoutClaimsMapping = ["viewer"],
            },
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        }, CancellationToken.None);

        var result = await service.ExchangeAsync(
            new PortalOAuthTokenRequest("authorization_code", code, PkceVerifier, RedirectUri, ClientId, null, false),
            "binding",
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    public async Task Authorize_PlainCodeChallengeMethod_RedirectsWithInvalidRequest()
    {
        await using var fixture = CreateOAuthAuthorizeFixture();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(allowAutoRedirect: false);
        var url = QueryHelpers.AddQueryString("/sharing/rest/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["state"] = "client-state",
            ["code_challenge"] = PkceVerifier,
            ["code_challenge_method"] = "plain",
        });

        using var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal("invalid_request", query["error"].ToString());
    }

    private static PortalOAuthStore CreateOAuthStore()
        => new(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);

    private static PortalOAuthTokenService CreateOAuthTokenService(PortalOAuthStore store)
    {
        var tokenOptions = Options.Create(new PortalTokenAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = false,
            OAuth2 = new PortalOAuth2Options { RequirePkce = true },
        });
        var services = new ServiceCollection();
        services.AddSingleton<IPortalTokenSourceValidator>(new PortalTokenSourceValidator(services.BuildServiceProvider()));
        var issuer = new PortalTokenIssuer(
            new InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services.BuildServiceProvider());
        var factory = Substitute.For<IHttpClientFactory>();
        return new PortalOAuthTokenService(
            issuer,
            store,
            new InMemoryAdminApiKeyStore(),
            new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(),
            new PortalJwtAccessTokenService(issuer, tokenOptions),
            new ClientCredentialsFederationService(factory, tokenOptions),
            tokenOptions);
    }

    private static PortalOAuthBroker CreateMultiProviderBroker(
        RecordingHttpHandler handler,
        PortalOAuthStore? store = null)
    {
        var oidcOptions = CreateMultiProviderOidcOptions();
        var env = Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>();
        env.EnvironmentName.Returns("Test");
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var verifier = new OidcPortalCredentialVerifier(
            oidcOptions,
            Substitute.For<IClaimsTransformation>(),
            new OidcConfigurationManagerCache(),
            NullLogger<OidcPortalCredentialVerifier>.Instance);
        return new PortalOAuthBroker(new PortalOAuthBrokerDependencies
        {
            OidcOptions = oidcOptions,
            OidcCredentialVerifier = verifier,
            Store = store ?? CreateOAuthStore(),
            HttpClientFactory = factory,
            Logger = NullLogger<PortalOAuthBroker>.Instance,
            HostEnvironment = env,
        });
    }

    private static IOptions<OidcAuthenticationOptions> CreateMultiProviderOidcOptions()
        => Options.Create(new OidcAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = false,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = ProviderAAuthority,
                ClientId = "client-a",
                ClientSecret = "secret-a",
            },
            Okta = new OktaProviderOptions
            {
                Enabled = true,
                OrgUrl = "idp-b.example.com",
                ClientId = "client-b",
                ClientSecret = "secret-b",
            },
        });

    private static WebAppFixture CreateOAuthAuthorizeFixture()
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
                builder.UseSetting("Authentication:PortalToken:Enabled", "true");
                builder.UseSetting("Authentication:PortalToken:RequireHttps", "false");
                builder.UseSetting("Authentication:PortalToken:OAuth2:RequirePkce", "true");
                builder.UseSetting("Authentication:PortalToken:OAuth2:AllowedRedirectUris:0", RedirectUri);
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", "https://idp-a.example.com");
                builder.UseSetting("Oidc:Generic:ClientId", "client-a");
                builder.UseSetting("Oidc:Generic:ClientSecret", "secret-a");
            });

    private static string ComputeS256(string verifier)
        => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
            {
                RequestedUris.Add(request.RequestUri);
                if (request.RequestUri.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
                {
                    var doc = """{"authorization_endpoint":"http://127.0.0.1:49991/authorize","token_endpoint":"http://127.0.0.1:49991/token"}""";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(doc, Encoding.UTF8, "application/json"),
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }
}
