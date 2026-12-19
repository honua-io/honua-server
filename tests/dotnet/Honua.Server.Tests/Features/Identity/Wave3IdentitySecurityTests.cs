// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Encodings.Web;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class Wave3IdentitySecurityTests
{
    private const string ProviderAAuthority = "http://127.0.0.1:49991";
    private const string IssuerA = "http://127.0.0.1:49991";
    private const string SubjectId = "rebound-or-deleted-user";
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

    [IntegrationTest]
    [Endpoint("POST /saml/slo")]
    public async Task Slo_UnsignedSamlResponse_IsRejectedAndKeepsSession()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        await using var fixture = CreateSamlFixture(cert);
        await fixture.InitializeAsync();
        var sessionId = await SeedSamlSessionAsync(fixture, "csrf-victim@example.com");
        using var client = fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Add("Cookie", $"{AdminAuthSessionStore.AuthSessionCookieName}={sessionId}");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = "forged" });

        using var response = await client.PostAsync("/saml/slo", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var scope = fixture.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        Assert.NotNull(await sessions.GetAuthenticatedSessionAsync(sessionId, CancellationToken.None));
    }

    [UnitTest]
    public async Task Validate_ResponseIdCollidingWithLogoutId_DoesNotPoisonLogoutReplay()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var options = CreateSamlOptions(cert);
        var replay = new SamlAssertionReplayCache(new InMemoryTokenReplayStore());
        var validator = new SamlAssertionValidator(Options.Create(options), replay);
        var logoutValidator = new SamlLogoutRequestValidator(Options.Create(options), replay);
        var signedXml = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "User", ["viewer"]));
        var poisonedXml = ReplaceResponseId(signedXml, "logout:_victim-logout-1");
        var logoutXml = XElement.Parse(
            $"""<samlp:LogoutRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" ID="_victim-logout-1" IssueInstant="{DateTimeOffset.UtcNow:O}" Destination="{options.SingleLogoutServiceUrl}" />""");

        var validation = validator.Validate(poisonedXml);
        var claimed = await logoutValidator.TryClaimAsync(logoutXml, "session-a", CancellationToken.None);

        Assert.True(validation.Succeeded, validation.FailureReason);
        Assert.True(claimed);
    }

    [UnitTest]
    public void Validate_NonBearerSubjectConfirmationMethod_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var options = CreateSamlOptions(cert);
        var validator = new SamlAssertionValidator(Options.Create(options));
        var hokXml = BuildSignedHolderOfKeyResponse(cert);

        var result = validator.Validate(hokXml);

        Assert.False(result.Succeeded);
        Assert.Contains("bearer", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("POST /saml/acs")]
    public async Task Acs_UncorrelatedSignedResponse_DoesNotConsumeAssertionReplayId()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        await using var fixture = CreateSamlFixture(cert);
        await fixture.InitializeAsync();
        const string requestId = "_solicited-req-1";
        var samlResponse = SamlTestAssertions.CreateSignedResponse(
            cert,
            "user@example.com",
            "user@example.com",
            "User",
            ["viewer"],
            responseInResponseTo: requestId,
            confirmationInResponseTo: requestId);
        using var uncorrelatedClient = fixture.CreateClient(allowAutoRedirect: false);
        using var firstContent = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = samlResponse });
        using var first = await uncorrelatedClient.PostAsync("/saml/acs", firstContent);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);

        var correlationCookie = IssueCorrelationCookie(fixture, requestId);
        using var correlatedClient = fixture.CreateClient(allowAutoRedirect: false);
        correlatedClient.DefaultRequestHeaders.Add("Cookie", correlationCookie);
        using var secondContent = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = samlResponse });
        using var second = await correlatedClient.PostAsync("/saml/acs", secondContent);

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
    }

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

        var result = await AuthenticateOperatorBearerAsync(bearerService, sessionStore, oauthStore, issued.Token);

        Assert.False(result.Succeeded);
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

    private static async Task<AuthenticateResult> AuthenticateOperatorBearerAsync(
        OperatorBearerTokenService bearerService,
        AdminAuthSessionStore sessionStore,
        PortalOAuthStore oauthStore,
        string token)
    {
        var services = new ServiceCollection()
            .AddSingleton(sessionStore)
            .AddSingleton(oauthStore)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.Authorization = $"Bearer {token}";
        var handler = new OperatorBearerAuthenticationHandler(
            CreateSchemeOptionsMonitor(), NullLoggerFactory.Instance, UrlEncoder.Default, bearerService);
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
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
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

    private static WebAppFixture CreateSamlFixture(X509Certificate2 cert)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
                builder.UseSetting("Saml:Enabled", "true");
                builder.UseSetting("Saml:EntityId", SamlTestAssertions.Audience);
                builder.UseSetting("Saml:IdpEntityId", SamlTestAssertions.Issuer);
                builder.UseSetting("Saml:AssertionConsumerServiceUrl", SamlTestAssertions.AcsUrl);
                builder.UseSetting("Saml:SingleLogoutServiceUrl", SamlTestAssertions.Audience + "/saml/slo");
                builder.UseSetting("Saml:IdpSingleSignOnServiceUrl", "https://idp.example.com/sso");
                builder.UseSetting("Saml:IdpSigningCertificate", SamlTestAssertions.ToBase64Der(cert));
            });

    private static SamlAuthenticationOptions CreateSamlOptions(X509Certificate2 cert) => new()
    {
        Enabled = true,
        EntityId = SamlTestAssertions.Audience,
        IdpEntityId = SamlTestAssertions.Issuer,
        IdpSigningCertificate = SamlTestAssertions.ToBase64Der(cert),
        AssertionConsumerServiceUrl = SamlTestAssertions.AcsUrl,
        SingleLogoutServiceUrl = SamlTestAssertions.Audience + "/saml/slo",
    };

    private static async Task<string> SeedSamlSessionAsync(WebAppFixture fixture, string nameId)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        return await store.CreateAuthenticatedSessionAsync(
            "saml", "opaque-token", idToken: null,
            [new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = nameId }],
            DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None);
    }

    private static string IssueCorrelationCookie(WebAppFixture fixture, string requestId)
    {
        using var scope = fixture.Services.CreateScope();
        var correlation = scope.ServiceProvider.GetRequiredService<SamlRequestCorrelation>();
        var http = new DefaultHttpContext();
        correlation.Issue(http, requestId);
        var setCookie = http.Response.Headers.SetCookie.Single()!;
        return setCookie.Split(';', 2)[0];
    }

    private static string ReplaceResponseId(string xml, string newId)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        doc.DocumentElement!.SetAttribute("ID", newId);
        return doc.OuterXml;
    }

    private static string BuildSignedHolderOfKeyResponse(X509Certificate2 cert)
    {
        var now = DateTimeOffset.UtcNow;
        var issue = now.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var nb = now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var noa = now.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var xml = $"""
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns="urn:oasis:names:tc:SAML:2.0:assertion" ID="_hok-resp-1" Version="2.0" IssueInstant="{issue}" Destination="{SamlTestAssertions.AcsUrl}">
              <Issuer>{SamlTestAssertions.Issuer}</Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <Assertion ID="_hok-assert-1" Version="2.0" IssueInstant="{issue}">
                <Issuer>{SamlTestAssertions.Issuer}</Issuer>
                <Subject>
                  <NameID>user@example.com</NameID>
                  <SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:holder-of-key">
                    <SubjectConfirmationData NotOnOrAfter="{noa}" Recipient="{SamlTestAssertions.AcsUrl}"/>
                  </SubjectConfirmation>
                </Subject>
                <Conditions NotBefore="{nb}" NotOnOrAfter="{noa}">
                  <AudienceRestriction><Audience>{SamlTestAssertions.Audience}</Audience></AudienceRestriction>
                </Conditions>
              </Assertion>
            </samlp:Response>
            """;
        return SignAssertionElement(xml, cert);
    }

    private static string SignAssertionElement(string xml, X509Certificate2 cert)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        var nsmgr = new XmlNamespaceManager(doc.NameTable);
        nsmgr.AddNamespace("saml", "urn:oasis:names:tc:SAML:2.0:assertion");
        var assertion = (XmlElement)doc.SelectSingleNode("//*[@ID='_hok-assert-1']")!;
        using var rsa = cert.GetRSAPrivateKey()!;
        var signed = new SignedXml(assertion) { SigningKey = rsa };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var reference = new Reference("#_hok-assert-1") { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        signed.ComputeSignature();
        assertion.InsertAfter(signed.GetXml(), assertion.SelectSingleNode("saml:Issuer", nsmgr));
        return doc.OuterXml;
    }

    private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));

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
