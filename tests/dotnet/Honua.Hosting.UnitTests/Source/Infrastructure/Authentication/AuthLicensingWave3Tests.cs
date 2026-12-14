// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Signing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class AuthLicensingWave3Tests
{
    private const string BootstrapAdminPassword = "Wave3-AdminPassword-12345!";
    private const string OperatorSigningKey = "wave3-operator-bearer-signing-key-at-least-32-bytes";
    private const string Referer = "https://wave3.example/";
    private const string UnknownPortalToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string FakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyLTEifQ.c2ln";

    [UnitTest]
    public void CanonicalSecurityActor_OperatorBearerWithStampedSubjectIssuer_MatchesAdminSessionIdentityKey()
    {
        const string idpIssuer = "https://idp.example.com";
        var sessionPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim("iss", idpIssuer),
        ], OidcAuthenticationExtensions.AdminSessionScheme));

        var bearerIdentity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim("iss", OperatorBearerOptions.DefaultIssuer),
        ], OidcAuthenticationExtensions.OperatorBearerScheme);
        CanonicalSecurityActor.StampFrameworkClaim(bearerIdentity, OwnerIdentityScope.SubjectIssuerClaim, idpIssuer);
        var bearerPrincipal = new ClaimsPrincipal(bearerIdentity);

        var sessionActor = CanonicalSecurityActor.Resolve(sessionPrincipal);
        var bearerActor = CanonicalSecurityActor.Resolve(bearerPrincipal);

        sessionActor.Should().NotBeNull();
        bearerActor.Should().NotBeNull();
        bearerActor!.SubjectIssuer.Should().Be(idpIssuer);
        CanonicalSecurityActor.ResolveIdentityKey(bearerActor.ActorId)
            .Should().Be(CanonicalSecurityActor.ResolveIdentityKey(sessionActor!.ActorId));
    }

    [UnitTest]
    public void CanonicalSecurityActor_BuiltInPasswordOperatorBearer_MatchesAdminSessionAndKeepsTransportIssuer()
    {
        var bootstrapId = ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString();
        var sessionPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, bootstrapId),
        ], OidcAuthenticationExtensions.AdminSessionScheme));

        var bearerPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, bootstrapId),
            new Claim("iss", OperatorBearerOptions.DefaultIssuer),
        ], OidcAuthenticationExtensions.OperatorBearerScheme));

        var sessionActor = CanonicalSecurityActor.Resolve(sessionPrincipal);
        var bearerActor = CanonicalSecurityActor.Resolve(bearerPrincipal);

        sessionActor.Should().NotBeNull();
        bearerActor.Should().NotBeNull();
        bearerActor!.SubjectIssuer.Should().Be(OperatorBearerOptions.DefaultIssuer);
        CanonicalSecurityActor.ResolveIdentityKey(bearerActor.ActorId)
            .Should().Be(CanonicalSecurityActor.ResolveIdentityKey(sessionActor!.ActorId));
    }

    [UnitTest]
    public void CanonicalSecurityActor_ExchangedPortalTokenWithStampedSubjectIssuer_PreservesUnqualifiedActorId()
    {
        const string idpIssuer = "https://idp.example.com";
        var portalIdentity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "crew-42"),
        ], PortalTokenAuthenticationExtensions.PortalTokenScheme);
        CanonicalSecurityActor.StampFrameworkClaim(portalIdentity, OwnerIdentityScope.SubjectIssuerClaim, idpIssuer);
        var portalPrincipal = new ClaimsPrincipal(portalIdentity);

        var actor = CanonicalSecurityActor.Resolve(portalPrincipal);

        actor.Should().NotBeNull();
        actor!.ActorId.Should().Be("portaltoken:subject:-:crew-42");
        actor.SubjectIssuer.Should().BeNull();
        OwnerIdentityScope.TryResolvePrincipalBindingKey(portalPrincipal)
            .Should().Be($"portaltoken:subject:{Uri.EscapeDataString(idpIssuer)}:crew-42:tenant:-");
    }

    [UnitTest]
    public async Task OperatorBearerTokenService_AdminPasswordBinding_IsServerKeyedAndRejectsUnkeyedMarker()
    {
        var service = CreateOperatorBearerService();
        var unkeyedMarker = PortalCredentialSourceVersion.ForAdminPassword(BootstrapAdminPassword);
        var binding = service.CreateAdminPasswordBinding(BootstrapAdminPassword);

        binding.AdminPasswordVersion.Should().NotBeNullOrEmpty();
        binding.AdminPasswordVersion.Should().NotBe(unkeyedMarker);

        var issuance = service.Issue(
        [
            new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString() },
            new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = "admin" },
        ], DateTimeOffset.UtcNow.AddMinutes(10), binding);

        issuance.Should().NotBeNull();
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(issuance!.Token);
        var claimValue = jwt.GetClaim(OperatorBearerTokenService.AdminPasswordVersionClaimType).Value;
        claimValue.Should().Be(binding.AdminPasswordVersion);
        claimValue.Should().NotBe(unkeyedMarker);

        var validation = await service.TryValidateAsync(issuance.Token);
        validation.Should().NotBeNull();
        service.MatchesAdminPasswordVersionTag(validation!.Binding.AdminPasswordVersion, BootstrapAdminPassword).Should().BeTrue();
        service.MatchesAdminPasswordVersionTag(validation.Binding.AdminPasswordVersion, "Rotated-AdminPassword-99999!").Should().BeFalse();
        service.MatchesAdminPasswordVersionTag(unkeyedMarker, BootstrapAdminPassword).Should().BeFalse();
    }

    [UnitTest]
    public async Task OperatorBearerAuthenticationHandler_AdminPasswordBearer_ValidatesKeyedTagAndMarksFailureOnRotation()
    {
        var tokenService = CreateOperatorBearerService();
        var apiKeyOptions = new ApiKeyAuthenticationOptions
        {
            EnvironmentName = "Test",
            AdminPassword = BootstrapAdminPassword,
        };
        var claims = new AdminAuthSessionClaim[]
        {
            new() { Type = ClaimTypes.NameIdentifier, Value = ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString() },
            new() { Type = ClaimTypes.Role, Value = "admin" },
        };

        var keyedIssuance = tokenService.Issue(
            claims,
            DateTimeOffset.UtcNow.AddMinutes(10),
            tokenService.CreateAdminPasswordBinding(BootstrapAdminPassword))!;

        var unkeyedIssuance = tokenService.Issue(
            claims,
            DateTimeOffset.UtcNow.AddMinutes(10),
            new OperatorBearerBinding(AdminPasswordVersion: PortalCredentialSourceVersion.ForAdminPassword(BootstrapAdminPassword)))!;

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOptions<ApiKeyAuthenticationOptions>>(Options.Create(apiKeyOptions))
            .BuildServiceProvider();

        var validContext = CreateBearerContext(services, "/ogc/features/collections", keyedIssuance.Token);
        var validResult = await AuthenticateOperatorBearerAsync(tokenService, validContext);
        validResult.Succeeded.Should().BeTrue();
        ApiKeyAuthenticationFailure.HasFailure(validContext).Should().BeFalse();

        var unkeyedContext = CreateBearerContext(services, "/ogc/features/collections", unkeyedIssuance.Token);
        var unkeyedResult = await AuthenticateOperatorBearerAsync(tokenService, unkeyedContext);
        unkeyedResult.Succeeded.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(unkeyedContext).Should().BeTrue();

        apiKeyOptions.AdminPassword = "Rotated-AdminPassword-99999!";
        var rotatedContext = CreateBearerContext(services, "/ogc/features/collections", keyedIssuance.Token);
        var rotatedResult = await AuthenticateOperatorBearerAsync(tokenService, rotatedContext);
        rotatedResult.Succeeded.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(rotatedContext).Should().BeTrue();

        var oauthContext = CreateBearerContext(services, "/sharing/rest/oauth2/userinfo", keyedIssuance.Token);
        var oauthResult = await AuthenticateOperatorBearerAsync(tokenService, oauthContext);
        oauthResult.Succeeded.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(oauthContext).Should().BeFalse();
    }

    [UnitTest]
    public async Task FileBackedLicenseService_UploadOlderThanRevokedLicenseInForce_IsRefusedAndNewerIsApplied()
    {
        var now = DateTimeOffset.UtcNow;
        var revokedInForce = CreateEnvelope("lic-revoked-t2", now.AddDays(-10), now.AddDays(30));
        var olderSuperseded = CreateEnvelope("lic-older-t1", now.AddDays(-30), now.AddDays(30));
        var newerReplacement = CreateEnvelope("lic-newer-t3", now.AddMinutes(-5), now.AddDays(60));

        var verifier = new AlwaysValidLicenseSignatureVerifier();

        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, revokedInForce);
        var publicKeySetting = "base64url:" + LicenseTestSupport.Base64Url(new byte[MlDsa65.PublicKeySize]);
        using var service = new FileBackedLicenseService(
            Options.Create(new LicenseOptions
            {
                AllowAdminUpload = true,
                LicensePath = directory.LicensePath,
                RevokedLicenseIds = ["lic-revoked-t2"],
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = publicKeySetting,
                },
            }),
            verifier,
            NullLogger<FileBackedLicenseService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
        service.GetSnapshot().ValidationState.Should().Be(LicenseValidationState.Revoked);

        using var olderStream = new MemoryStream(olderSuperseded);
        var olderResult = await service.UploadLicenseAsync(olderStream, CancellationToken.None);
        olderResult.Success.Should().BeFalse();
        olderResult.Message.Should().Contain("issued before the license in force");
        service.GetSnapshot().ValidationState.Should().Be(LicenseValidationState.Revoked);

        using var newerStream = new MemoryStream(newerReplacement);
        var newerResult = await service.UploadLicenseAsync(newerStream, CancellationToken.None);
        newerResult.Success.Should().BeTrue(newerResult.Message);
        service.GetSnapshot().IsValid.Should().BeTrue();
        service.GetSnapshot().LicenseId.Should().Be("lic-newer-t3");
    }

    [UnitTheory]
    [InlineData("ApiKey")]
    [InlineData("ApiKey ")]
    [InlineData("ApiKey   ")]
    [InlineData("  apikey  ")]
    public async Task ApiKeyAuthenticationHandler_BlankAuthorizationApiKey_FailsClosedAndIsNotMasked(string authorization)
    {
        var store = new InMemoryAdminApiKeyStore();
        var created = await store.CreateAsync("valid-key", ["admin:read"], null, "test", CancellationToken.None);

        var alone = new DefaultHttpContext();
        alone.Request.Headers.Authorization = authorization;
        alone.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.1");
        ApiKeyAuthenticationFailure.HasPresentedApiKey(alone.Request).Should().BeTrue();

        var aloneResult = await AuthenticateApiKeyAsync(store, alone);
        aloneResult.Succeeded.Should().BeFalse();
        aloneResult.None.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(alone).Should().BeTrue();

        var pairedWithValidHeader = new DefaultHttpContext();
        pairedWithValidHeader.Request.Headers["X-API-Key"] = created.Key;
        pairedWithValidHeader.Request.Headers.Authorization = authorization;
        pairedWithValidHeader.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.1");

        var pairedResult = await AuthenticateApiKeyAsync(store, pairedWithValidHeader);
        pairedResult.Succeeded.Should().BeFalse();
        pairedResult.None.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(pairedWithValidHeader).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("Bearer")]
    [InlineData("Bearer   ")]
    public async Task PortalTokenAuthenticationHandler_BlankOrMalformedGeoServicesHeader_FailsClosedAndIsNotMasked(string headerValue)
    {
        var store = new InMemoryAdminApiKeyStore();
        var readKey = await store.CreateAsync("read-key", ["read:test"], null, "test", CancellationToken.None);
        await using var services = CreatePortalTokenServices(store);

        var alone = CreatePortalContext(services, "/ogc/features/conformance");
        alone.Request.Headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader] = headerValue;
        await RunPortalMiddlewareAsync(alone);
        ApiKeyAuthenticationFailure.HasFailure(alone).Should().BeTrue();

        var besideAuthenticated = CreatePortalContext(services, "/ogc/features/conformance");
        besideAuthenticated.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")], AuthenticationExtensions.ApiKeyScheme));
        besideAuthenticated.Request.Headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader] = headerValue;
        await RunPortalMiddlewareAsync(besideAuthenticated);
        ApiKeyAuthenticationFailure.HasFailure(besideAuthenticated).Should().BeTrue();

        var besideValidQuery = CreatePortalContext(services, "/ogc/features/conformance");
        besideValidQuery.Request.QueryString = new QueryString("?token=" + Uri.EscapeDataString(readKey.Key));
        besideValidQuery.Request.Headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader] = headerValue;
        await RunPortalMiddlewareAsync(besideValidQuery);
        besideValidQuery.User.Identity?.IsAuthenticated.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(besideValidQuery).Should().BeTrue();

        var besideValidSecondHeader = CreatePortalContext(services, "/ogc/features/conformance");
        besideValidSecondHeader.Request.Headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader] =
            new Microsoft.Extensions.Primitives.StringValues(["Bearer " + readKey.Key, headerValue]);
        await RunPortalMiddlewareAsync(besideValidSecondHeader);
        besideValidSecondHeader.User.Identity?.IsAuthenticated.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(besideValidSecondHeader).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("/ogc/features/collections", true)]
    [InlineData("/ogc/services/test/wms", true)]
    [InlineData("/wfs", true)]
    [InlineData("/odata/$metadata", true)]
    [InlineData("/stac/collections", true)]
    [InlineData("/tiles/0/tile.json", true)]
    [InlineData("/ogc/features/collections", false)]
    [InlineData("/wfs", false)]
    public async Task PortalTokenAuthenticationHandler_RejectedPortalOrBearerTokenOnNonRestRoutes_MarksRefusal(
        string path,
        bool asBearerHeader)
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());
        var context = CreatePortalContext(services, path);
        if (asBearerHeader)
        {
            context.Request.Headers.Authorization = "Bearer " + FakeJwt;
        }
        else
        {
            context.Request.QueryString = new QueryString("?token=" + UnknownPortalToken);
        }

        await RunPortalMiddlewareAsync(context);

        context.User.Identity?.IsAuthenticated.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(context).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("/scim/v2/Users")]
    [InlineData("/scim/v2/ServiceProviderConfig")]
    [InlineData("/internal/control-plane/scheduled-tick")]
    [InlineData("/internal/control-plane/backstop/sweep")]
    [InlineData("/api/v1/cloud-demo/reset")]
    [InlineData("/sharing/rest/oauth2/userinfo")]
    [InlineData("/mcp")]
    public async Task EndpointOwnedBearerPaths_BearerCredentials_PassThroughToEndpointContract(string path)
    {
        await using var portalServices = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());
        foreach (var token in new[] { "static-endpoint-bearer-token", UnknownPortalToken, FakeJwt })
        {
            var portalContext = CreatePortalContext(portalServices, path);
            portalContext.Request.Headers.Authorization = "Bearer " + token;
            await RunPortalMiddlewareAsync(portalContext);
            ApiKeyAuthenticationFailure.HasFailure(portalContext).Should().BeFalse(
                $"{path} validates its own Bearer contract rather than failing in PortalToken refusal");
        }

        var operatorService = CreateOperatorBearerService();
        var invalidOperatorBearer = operatorService.Issue(
        [
            new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = "operator-1" },
            new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = "admin" },
        ], DateTimeOffset.UtcNow.AddMinutes(10), new OperatorBearerBinding(Session: "ended-session"))!.Token;

        await using var operatorServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        var operatorContext = CreateBearerContext(operatorServices, path, invalidOperatorBearer);
        var operatorResult = await AuthenticateOperatorBearerAsync(operatorService, operatorContext);
        operatorResult.Succeeded.Should().BeFalse();
        ApiKeyAuthenticationFailure.HasFailure(operatorContext).Should().BeFalse(
            $"{path} validates its own Bearer contract rather than failing in OperatorBearer refusal");
    }

    [UnitTest]
    public async Task PortalTokenAuthenticationHandler_OAuth2AndMcpExternalJwtAndStacCursor_PreserveExpectedExclusions()
    {
        await using var services = CreatePortalTokenServices(new InMemoryAdminApiKeyStore());

        var oauthUserInfo = CreatePortalContext(services, "/sharing/rest/oauth2/userinfo");
        oauthUserInfo.Request.Headers.Authorization = "Bearer " + UnknownPortalToken;
        await RunPortalMiddlewareAsync(oauthUserInfo);
        ApiKeyAuthenticationFailure.HasFailure(oauthUserInfo).Should().BeFalse();

        var mcpExternalJwt = CreatePortalContext(services, "/mcp");
        mcpExternalJwt.Request.Headers.Authorization = "Bearer " + FakeJwt;
        await RunPortalMiddlewareAsync(mcpExternalJwt);
        ApiKeyAuthenticationFailure.HasFailure(mcpExternalJwt).Should().BeFalse();

        var stacCursor = CreatePortalContext(services, "/stac/search");
        stacCursor.Request.QueryString = new QueryString("?token=offset:10");
        await RunPortalMiddlewareAsync(stacCursor);
        ApiKeyAuthenticationFailure.HasFailure(stacCursor).Should().BeFalse();
    }

    [UnitTest]
    public async Task PortalTokenAuthenticationHandler_ValidBearerPortalToken_ClearsPriorJwtFailureWithoutMaskingApiKeyFailure()
    {
        var store = new InMemoryAdminApiKeyStore();
        var readKey = await store.CreateAsync("read-key", ["read:test"], null, "test", CancellationToken.None);
        await using var services = CreatePortalTokenServices(store);
        var issued = await services.GetRequiredService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest("alice", "Alice", null, ["reader"], PortalTokenClientType.Referer, Referer, DateTimeOffset.UtcNow.AddMinutes(5)),
            CancellationToken.None);

        var cooperativeContext = CreatePortalContext(services, "/ogc/features/collections");
        ApiKeyAuthenticationFailure.MarkBearerFailure(cooperativeContext);
        cooperativeContext.Request.Headers.Authorization = "Bearer " + issued.Token;
        await RunPortalMiddlewareAsync(cooperativeContext);
        cooperativeContext.User.Identity!.IsAuthenticated.Should().BeTrue();
        ApiKeyAuthenticationFailure.HasFailure(cooperativeContext).Should().BeFalse();

        var maskedKeyContext = CreatePortalContext(services, "/ogc/features/collections");
        ApiKeyAuthenticationFailure.MarkBearerFailure(maskedKeyContext);
        ApiKeyAuthenticationFailure.MarkRefusedCredential(maskedKeyContext);
        maskedKeyContext.Request.Headers.Authorization = "Bearer " + issued.Token;
        await RunPortalMiddlewareAsync(maskedKeyContext);
        ApiKeyAuthenticationFailure.HasFailure(maskedKeyContext).Should().BeTrue();

        var queryDoesNotClearBearerFailure = CreatePortalContext(services, "/ogc/features/collections");
        ApiKeyAuthenticationFailure.MarkBearerFailure(queryDoesNotClearBearerFailure);
        queryDoesNotClearBearerFailure.Request.QueryString = new QueryString("?token=" + Uri.EscapeDataString(readKey.Key));
        await RunPortalMiddlewareAsync(queryDoesNotClearBearerFailure);
        ApiKeyAuthenticationFailure.HasFailure(queryDoesNotClearBearerFailure).Should().BeTrue();
    }

    [UnitTest]
    public async Task ApiKeyAuthenticationFailure_BearerOnlyFailure_Writes401WithBearerChallenge()
    {
        await using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/ogc/features/collections";
        context.Response.Body = new MemoryStream();
        ApiKeyAuthenticationFailure.MarkRefusedBearerCredential(context);

        var app = new ApplicationBuilder(services);
        app.UseApiKeyAuthenticationRejection();
        app.Run(_ => throw new InvalidOperationException("Rejected bearer must not reach the endpoint."));
        await app.Build()(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        context.Response.Headers.WWWAuthenticate.ToString().Should().Be("Bearer");
    }

    [UnitTest]
    public void MetadataDocumentByteCache_ScopeKeyForRequest_PartitionsSameSubjectAcrossIssuers()
    {
        var contextA = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "shared-subject"),
                new Claim("iss", "https://idp-a.example.com"),
                new Claim(ClaimTypes.Role, "reader"),
            ], "Bearer")),
        };

        var contextB = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "shared-subject"),
                new Claim("iss", "https://idp-b.example.com"),
                new Claim(ClaimTypes.Role, "reader"),
            ], "Bearer")),
        };

        var keyA = MetadataDocumentByteCache.ScopeKeyForRequest(contextA, "wms-caps");
        var keyB = MetadataDocumentByteCache.ScopeKeyForRequest(contextB, "wms-caps");

        keyA.Should().NotBe(keyB);
    }

    private static OperatorBearerTokenService CreateOperatorBearerService() =>
        new(Options.Create(new OperatorBearerOptions
        {
            Enabled = true,
            SigningKey = OperatorSigningKey,
            Issuer = OperatorBearerOptions.DefaultIssuer,
            Audience = OperatorBearerOptions.DefaultAudience,
            MaxLifetimeMinutes = 30,
        }));

    private static DefaultHttpContext CreateBearerContext(IServiceProvider services, string path, string token)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer " + token;
        return context;
    }

    private static async Task<AuthenticateResult> AuthenticateOperatorBearerAsync(
        OperatorBearerTokenService tokenService,
        HttpContext context)
    {
        var handler = new OperatorBearerAuthenticationHandler(
            CreateSchemes(),
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            tokenService);
        await handler.InitializeAsync(
            new AuthenticationScheme(OidcAuthenticationExtensions.OperatorBearerScheme, null, typeof(OperatorBearerAuthenticationHandler)),
            context);
        return await handler.AuthenticateAsync();
    }

    private static async Task<AuthenticateResult> AuthenticateApiKeyAsync(IAdminApiKeyStore store, HttpContext context)
    {
        var dependencies = new ApiKeyAuthenticationDependencies(
            Options.Create(new ApiKeyAuthenticationOptions
            {
                EnvironmentName = "Production",
                AdminPassword = BootstrapAdminPassword,
            }),
            secretResolver: null,
            adminApiKeyStore: store);
        var handler = new ApiKeyAuthenticationHandler(CreateSchemes(), NullLoggerFactory.Instance, UrlEncoder.Default, dependencies);
        await handler.InitializeAsync(
            new AuthenticationScheme(AuthenticationExtensions.ApiKeyScheme, null, typeof(ApiKeyAuthenticationHandler)),
            context);
        return await handler.AuthenticateAsync();
    }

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

    private static IOptionsMonitor<AuthenticationSchemeOptions> CreateSchemes()
    {
        var schemes = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        schemes.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
        return schemes;
    }

    private static byte[] CreateEnvelope(string licenseId, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "honua.license/v2",
            licenseId,
            licensedTo = "Honua Test Operator",
            edition = "Pro",
            issuedAt,
            expiresAt,
            entitlements = LicenseTestSupport.ActiveEntitlementsFor(HonuaEdition.Pro),
        });
        var envelope = JsonSerializer.Serialize(new
        {
            version = 2,
            signatureAlgorithm = MlDsa65.Algorithm,
            keyId = LicenseTestSupport.KeyId,
            payload = LicenseTestSupport.Base64Url(payload),
            signature = LicenseTestSupport.Base64Url(new byte[MlDsa65.SignatureSize]),
        });
        return Encoding.UTF8.GetBytes(envelope);
    }

    private sealed class AlwaysValidLicenseSignatureVerifier : ILicenseSignatureVerifier
    {
        public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature) => true;
    }

    private sealed class TemporaryLicenseDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

        public string LicensePath => Path.Join(_directory.FullName, "license.honua-license.json");

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
