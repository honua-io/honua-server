// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class PortalOAuthClientCredentialsTests
{
    private const string ClientIp = "203.0.113.10";

    private static readonly string[] ClientCredentialsGrantTypes = ["client_credentials"];
    private static readonly string[] AuthorizationCodeGrantTypes = ["authorization_code"];
    private static readonly string[] ReadOnlyScopes = ["features:read"];
    private static readonly string[] ReadWriteScopes = ["features:read", "features:write"];
    private static readonly string[] ParcelsRead = ["read:parcels"];
    private static readonly string[] ParcelsWrite = ["write:parcels"];
    private static readonly string[] AdminAll = ["admin:*"];

    [UnitTest]
    public async Task Exchange_ClientCredentials_WhenDisabled_ReturnsUnsupportedGrantType()
    {
        var (service, _, secret) = await CreateServiceAsync(enableClientCredentials: false);

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest(secret),
            requestBinding: "ignored",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("unsupported_grant_type");
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_WhenEnabledWithFullAdminSecret_MintsIpBoundAdminTokenAndNoRefresh()
    {
        var (service, issuer, secret) = await CreateServiceAsync(
            enableClientCredentials: true,
            permissions: ["admin:*", "field-editor"]);

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest(secret),
            requestBinding: "ignored-for-client-credentials",
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.AccessToken.Should().NotBeNullOrWhiteSpace();
        result.ExpiresInSeconds.Should().BeGreaterThan(0);
        // client_credentials never issues a refresh token (RFC 6749 §4.4.3).
        result.RefreshToken.Should().BeNull();

        // The token is IP-bound: it validates only from the issuing client IP. The
        // hydrated principal carries the admin role the key confers on X-API-Key, and
        // no permission label becomes a role.
        var validation = await issuer.ValidateAsync(
            result.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: ClientIp),
            CancellationToken.None);
        validation.Should().NotBeNull();
        validation!.Principal.IsInRole("admin").Should().BeTrue();
        validation.Principal.IsInRole("admin:*").Should().BeFalse();
        validation.Principal.IsInRole("field-editor").Should().BeFalse();
        validation.Principal.FindFirstValue("auth_type").Should().NotBeNull();

        var wrongIp = await issuer.ValidateAsync(
            result.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: "203.0.113.99"),
            CancellationToken.None);
        wrongIp.Should().BeNull("the token is bound to the issuing client IP");
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_TokenFollowsTheApiKeyItWasIssuedFrom()
    {
        var keyExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var (service, issuer, secret, keyStore, keyId) = await CreateKeyBoundServiceAsync(
            enableClientCredentials: true,
            permissions: ["admin:*"],
            keyExpiresAt: keyExpiresAt);

        var result = await service.ExchangeAsync(ClientCredentialsRequest(secret), requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        // The token lifetime is clamped to the key's own expiry.
        result.ExpiresInSeconds.Should().BeLessThanOrEqualTo(5 * 60);
        var binding = new PortalTokenBinding(Referer: null, ClientIp: ClientIp);
        (await issuer.ValidateAsync(result.AccessToken!, binding, CancellationToken.None)).Should().NotBeNull();

        await keyStore.RevokeAsync(keyId, CancellationToken.None);

        (await issuer.ValidateAsync(result.AccessToken!, binding, CancellationToken.None))
            .Should().BeNull("the API key the token was issued from was revoked");
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_UnheldScope_FailsClosedWithInvalidScope()
    {
        var (service, _, secret) = await CreateServiceAsync(
            enableClientCredentials: true,
            permissions: ["admin:*"]);

        var request = ClientCredentialsRequest(secret) with { Scope = "field-editor admin:everything" };
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeFalse("requesting scopes the key does not hold must fail closed per RFC 6749");
        result.Error.Should().Be("invalid_scope");
        result.AccessToken.Should().BeNull();
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_ScopeWithHeldAndUnheldRoles_GrantsOnlyHeldRoles()
    {
        var (service, issuer, secret) = await CreateServiceAsync(
            enableClientCredentials: true,
            permissions: ["admin:*"]);

        var request = ClientCredentialsRequest(secret) with { Scope = "admin field-editor" };
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        var validation = await issuer.ValidateAsync(
            result.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: ClientIp),
            CancellationToken.None);
        validation.Should().NotBeNull();
        validation!.Principal.IsInRole("admin").Should().BeTrue();
        validation.Principal.IsInRole("field-editor").Should().BeFalse();
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_ConstrainedKeys_AreRefusedNotProjectedAsRoles()
    {
        // X-API-Key authenticates these keys as non-admin principals with
        // permission claims. A token holds roles only, so the exchange is refused
        // instead of turning a label such as "field-editor" into a role.
        var operation = AdminApiKeyPermission.CreateApprovedOperationGrants(
            "PUT", "/api/v1/admin/metadata/layers/1/filter", "tenant-a");
        string[][] grants =
        [
            ["services:read", "services:write"],
            ["field-editor"],
            ["read:allowed-service"],
            ["write:allowed-service/1"],
            ["admin:read"],
            ["admin:read", "admin:approve"],
            ["ops:read"],
            operation.ToArray(),
            [.. operation, "admin:*"]
        ];

        foreach (var permissions in grants)
        {
            var (service, _, secret) = await CreateServiceAsync(
                enableClientCredentials: true,
                permissions: permissions);

            var result = await service.ExchangeAsync(
                ClientCredentialsRequest(secret),
                requestBinding: "x",
                CancellationToken.None);

            result.Succeeded.Should().BeFalse(string.Join(',', permissions));
            result.Error.Should().Be("unauthorized_client");
            result.AccessToken.Should().BeNull();
        }
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_UnknownSecret_ReturnsInvalidClient()
    {
        var (service, _, _) = await CreateServiceAsync(enableClientCredentials: true);

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest("hnua_not-a-real-key"),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_MissingSecret_ReturnsInvalidClient()
    {
        var (service, _, _) = await CreateServiceAsync(enableClientCredentials: true);

        var request = ClientCredentialsRequest(clientSecret: null);
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task Exchange_ClientCredentials_MissingClientIp_ReturnsInvalidRequest()
    {
        var (service, _, secret) = await CreateServiceAsync(enableClientCredentials: true);

        var request = ClientCredentialsRequest(secret) with { ClientIp = null };
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_request");
    }

    [UnitTest]
    public async Task Exchange_FirstClassClient_MintsTokenCarryingGrantedScopesMappedToPermissions()
    {
        var (service, issuer, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadWriteScopes,
            scopeDefinitions:
            [
                ("features:read", ParcelsRead),
                ("features:write", ParcelsWrite),
            ]);

        var request = FirstClassRequest(clientId, secret) with { Scope = "features:read" };
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        // The token response carries exactly the granted scope (RFC 6749 §5.1).
        result.Scope.Should().Be("features:read");
        result.RefreshToken.Should().BeNull();

        var validation = await issuer.ValidateAsync(
            result.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: ClientIp),
            CancellationToken.None);
        validation.Should().NotBeNull();
        // The granted scope maps to its catalogue permission; the unrequested scope's
        // permission is absent (scope narrowing through the catalogue).
        LayerScopedWriteKey.AllowsRead(validation!.Principal, "parcels", "1").Should().BeTrue();
        LayerScopedWriteKey.AllowsWrite(validation.Principal, "parcels", "1").Should().BeFalse();
    }

    [UnitTest]
    public async Task Exchange_FirstClassClientWithWriteScope_EditsOnlyTheGrantedService()
    {
        var (service, issuer, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadWriteScopes,
            scopeDefinitions: [("features:write", ParcelsWrite)]);

        var principal = await ExchangeForPrincipalAsync(
            service, issuer, FirstClassRequest(clientId, secret) with { Scope = "features:write" });

        var context = new DefaultHttpContext
        {
            User = principal,
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        (await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(context, NamedService("parcels")))
            .Should().BeNull("a null result allows the edit");
        (await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(context, NamedService("zoning")))
            .Should().NotBeNull();
        principal.HasClaim(static claim => claim.Type == "api_key_id").Should().BeFalse();
    }

    [UnitTest]
    public async Task Exchange_FirstClassClientGrantedNoScope_HoldsNoResourceAuthority()
    {
        var (service, issuer, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions: [("features:read", ParcelsRead)]);

        var principal = await ExchangeForPrincipalAsync(
            service, issuer, FirstClassRequest(clientId, secret) with { Scope = "features:unknown" });

        principal.IsInRole("admin").Should().BeFalse();
        var read = AccessPolicyHelpers.EvaluateScopedKeyAccess(principal, "parcels", "1", AuthorizationOperation.Query);
        read.Should().NotBeNull("the token is governed by its grants");
        read!.Value.IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Exchange_FirstClassClientWithApprovedOperationScope_ReturnsInvalidScope()
    {
        var (service, _, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions:
            [
                ("features:read", [AdminApiKeyPermission.CreateApprovedOperationGrant("PUT", "/api/v1/admin/layers/1")]),
            ]);

        var result = await service.ExchangeAsync(
            FirstClassRequest(clientId, secret), requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_scope");
    }

    private static async Task<ClaimsPrincipal> ExchangeForPrincipalAsync(
        PortalOAuthTokenService service, IPortalTokenIssuer issuer, PortalOAuthTokenRequest request)
    {
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);
        result.Succeeded.Should().BeTrue();
        var validation = await issuer.ValidateAsync(
            result.AccessToken!, new PortalTokenBinding(Referer: null, ClientIp: ClientIp), CancellationToken.None);
        validation.Should().NotBeNull();
        return validation!.Principal;
    }

    private static MetadataV2Service NamedService(string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = name, Name = name },
    };

    [UnitTest]
    public async Task Exchange_FirstClassClient_RequestedScopeOutsideAllowList_IsDropped()
    {
        var (service, issuer, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions:
            [
                ("features:read", ParcelsRead),
                ("admin:all", AdminAll),
            ]);

        var request = FirstClassRequest(clientId, secret) with { Scope = "features:read admin:all" };
        var result = await service.ExchangeAsync(request, requestBinding: "x", CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Scope.Should().Be("features:read");

        var validation = await issuer.ValidateAsync(
            result.AccessToken!,
            new PortalTokenBinding(Referer: null, ClientIp: ClientIp),
            CancellationToken.None);
        LayerScopedWriteKey.AllowsRead(validation!.Principal, "parcels", "1").Should().BeTrue();
        validation.Principal.IsInRole("admin:*").Should().BeFalse("a scope outside the client allow-list is never escalated");
    }

    [UnitTest]
    public async Task Exchange_FirstClassClient_NotAuthorizedForGrant_ReturnsUnauthorizedClient()
    {
        var (service, _, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: AuthorizationCodeGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions: Array.Empty<(string, string[])>());

        var result = await service.ExchangeAsync(
            FirstClassRequest(clientId, secret),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("unauthorized_client");
    }

    [UnitTest]
    public async Task Exchange_FirstClassClient_WrongSecret_FallsBackAndFailsInvalidClient()
    {
        var (service, _, clientId, _) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions: Array.Empty<(string, string[])>());

        var result = await service.ExchangeAsync(
            FirstClassRequest(clientId, "secret_wrong"),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_client");
    }

    [UnitTest]
    public async Task Exchange_FirstClassClient_WhenEnableClientCredentialsIsFalse_MintsTokenWithoutEnablingApiKeyOrFederationFallback()
    {
        using var handler = new RecordingHandler(_ => HtmlOk());
        var (service, clientId, secret) = await CreateFlagOffFirstClassServiceAsync(handler);

        var ok = await service.ExchangeAsync(
            FirstClassRequest(clientId, secret) with { Scope = "features:read" },
            requestBinding: "x",
            CancellationToken.None);
        ok.Succeeded.Should().BeTrue();
        ok.AccessToken.Should().NotBeNullOrWhiteSpace();
        ok.Scope.Should().Be("features:read");

        var wrongSecret = await service.ExchangeAsync(
            FirstClassRequest(clientId, "secret_wrong"),
            requestBinding: "x",
            CancellationToken.None);
        wrongSecret.Succeeded.Should().BeFalse();
        wrongSecret.Error.Should().Be("invalid_client");
        handler.Calls.Should().Be(0, "federation must remain disabled when EnableClientCredentials is false");
    }

    [UnitTest]
    public async Task AuthorizationCode_FederatedSourceExpiry_ClampsAccessAndRefreshTokens()
    {
        var (service, store) = CreateCodeExchangeService();
        var sourceExpires = DateTimeOffset.UtcNow.AddMinutes(2);
        var code = await store.CreateAuthorizationCodeAsync(
            AuthorizationCode(sourceExpires),
            CancellationToken.None);

        var result = await service.ExchangeAsync(
            new PortalOAuthTokenRequest(
                GrantType: "authorization_code",
                Code: code,
                CodeVerifier: null,
                RedirectUri: "https://app.example/cb",
                ClientId: "desktop",
                RefreshToken: null,
                IncludeRefreshToken: true),
            requestBinding: "https://app.example/cb",
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.ExpiresInSeconds.Should().BeInRange(30, 150);
        result.RefreshToken.Should().NotBeNullOrWhiteSpace();

        var stored = await store.GetRefreshTokenAsync(result.RefreshToken, CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.ExpiresAt.Should().BeCloseTo(sourceExpires, TimeSpan.FromSeconds(2));
        stored.Principal.Source!.ExpiresAt.Should().Be(sourceExpires);

        var refreshed = await service.ExchangeAsync(
            new PortalOAuthTokenRequest(
                GrantType: "refresh_token",
                Code: null,
                CodeVerifier: null,
                RedirectUri: null,
                ClientId: "desktop",
                RefreshToken: result.RefreshToken,
                IncludeRefreshToken: true),
            requestBinding: "https://app.example/cb",
            CancellationToken.None);

        refreshed.Succeeded.Should().BeTrue();
        refreshed.ExpiresInSeconds.Should().BeInRange(30, 150);
    }

    [UnitTest]
    public async Task AuthorizationCode_ExpiredFederatedSource_IsRejected()
    {
        var (service, store) = CreateCodeExchangeService();
        var code = await store.CreateAuthorizationCodeAsync(
            AuthorizationCode(DateTimeOffset.UtcNow.AddMinutes(-1)),
            CancellationToken.None);

        var result = await service.ExchangeAsync(
            new PortalOAuthTokenRequest(
                GrantType: "authorization_code",
                Code: code,
                CodeVerifier: null,
                RedirectUri: "https://app.example/cb",
                ClientId: "desktop",
                RefreshToken: null,
                IncludeRefreshToken: true),
            requestBinding: "https://app.example/cb",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_grant");
        result.AccessToken.Should().BeNull();
        result.RefreshToken.Should().BeNull();
    }

    [UnitTest]
    public async Task Exchange_ValidAdminApiKey_WithFederationEnabled_DoesNotCallIdp()
    {
        // A Honua admin API key is accepted locally. The stub answers 200
        // text/html so a federation-first regression cannot mint a token and is visible
        // as a call.
        var handler = new RecordingHandler(_ => HtmlOk());
        var (service, _, secret, _, _) = await CreateKeyBoundServiceAsync(
            enableClientCredentials: true,
            permissions: AdminAll,
            httpClientFactory: new RecordingHttpClientFactory(handler),
            federationOptions: FederationOn());

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest(secret),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Error.Should().BeNull();
        handler.Calls.Should().Be(0);
    }

    [UnitTest]
    public async Task Exchange_FirstClassClientSecret_WithFederationEnabled_DoesNotCallIdp()
    {
        var handler = new RecordingHandler(_ => HtmlOk());
        var (service, _, clientId, secret) = await CreateFirstClassServiceAsync(
            allowedGrantTypes: ClientCredentialsGrantTypes,
            allowedScopes: ReadOnlyScopes,
            scopeDefinitions: [("features:read", ParcelsRead)],
            httpClientFactory: new RecordingHttpClientFactory(handler),
            federationOptions: FederationOn());

        var result = await service.ExchangeAsync(
            FirstClassRequest(clientId, secret) with { Scope = "features:read" },
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        handler.Calls.Should().Be(0);
    }

    [UnitTest]
    public async Task Exchange_ConstrainedApiKey_WithFederationEnabled_IsRefusedWithoutCallingIdp()
    {
        var handler = new RecordingHandler(_ => HtmlOk());
        var (service, _, secret, _, _) = await CreateKeyBoundServiceAsync(
            enableClientCredentials: true,
            permissions: ["field-editor"],
            httpClientFactory: new RecordingHttpClientFactory(handler),
            federationOptions: FederationOn());

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest(secret),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("unauthorized_client");
        handler.Calls.Should().Be(0);
    }

    [UnitTest]
    public async Task Exchange_FederationHtmlSuccessBody_ReturnsInvalidClient()
    {
        var handler = new RecordingHandler(_ => HtmlOk());
        var (service, _, _, _, _) = await CreateKeyBoundServiceAsync(
            enableClientCredentials: true,
            httpClientFactory: new RecordingHttpClientFactory(handler),
            federationOptions: FederationOn());

        var result = await service.ExchangeAsync(
            ClientCredentialsRequest("not-a-local-secret"),
            requestBinding: "x",
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("invalid_client");
        handler.Calls.Should().Be(1);
    }

    private static PortalOAuthClientCredentialsFederationOptions FederationOn()
        => new()
        {
            Enabled = true,
            TokenEndpoint = "https://idp.example/oauth/token",
            GrantedRoles = ["services:read"],
        };

    private static HttpResponseMessage HtmlOk()
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>ok</body></html>", Encoding.UTF8, "text/html"),
        };

    private static PortalOAuthAuthorizationCode AuthorizationCode(DateTimeOffset sourceExpires)
        => new()
        {
            ClientId = "desktop",
            RedirectUri = "https://app.example/cb",
            ExpirationMinutes = 60,
            Principal = PortalOAuthPrincipal.From(new PortalCredentialPrincipal(
                "named.user@example.com",
                "Named User",
                null,
                ["org_user"],
                Source: new PortalCredentialSource(
                    PortalCredentialSourceKind.FederatedToken,
                    Reference: "https://idp.example|named.user@example.com",
                    ExpiresAt: sourceExpires))),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };

    private static (PortalOAuthTokenService Service, PortalOAuthStore Store) CreateCodeExchangeService()
    {
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { RequirePkce = false },
        });
        var jwtService = new PortalJwtAccessTokenService(issuer, options);
        var federation = new ClientCredentialsFederationService(new NullHttpClientFactory(), options);
        var service = new PortalOAuthTokenService(
            issuer,
            store,
            new InMemoryAdminApiKeyStore(),
            new InMemoryOAuthClientStore(),
            new InMemoryOAuthScopeCatalogue(),
            jwtService,
            federation,
            options);
        return (service, store);
    }

    private static PortalOAuthTokenRequest FirstClassRequest(string clientId, string? clientSecret)
        => new(
            GrantType: "client_credentials",
            Code: null,
            CodeVerifier: null,
            RedirectUri: null,
            ClientId: clientId,
            RefreshToken: null,
            IncludeRefreshToken: false,
            ClientSecret: clientSecret,
            Scope: null,
            ClientIp: ClientIp);

    private static async Task<(PortalOAuthTokenService Service, string ClientId, string Secret)>
        CreateFlagOffFirstClassServiceAsync(RecordingHandler handler)
    {
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var clientStore = new InMemoryOAuthClientStore();
        var created = await clientStore.CreateAsync(
            new OAuthClientRegistration("etl-worker", OAuthClientType.Confidential, ClientCredentialsGrantTypes, [], ReadOnlyScopes, null, "test"),
            CancellationToken.None);
        var scopeCatalogue = new InMemoryOAuthScopeCatalogue();
        await scopeCatalogue.DefineAsync(new OAuthScopeDefinition("features:read", "features:read", ParcelsRead), CancellationToken.None);
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { EnableClientCredentials = false, ClientCredentialsFederation = FederationOn() },
        });
        var service = new PortalOAuthTokenService(
            issuer, store, new InMemoryAdminApiKeyStore(), clientStore, scopeCatalogue,
            new PortalJwtAccessTokenService(issuer, options),
            new ClientCredentialsFederationService(new RecordingHttpClientFactory(handler), options),
            options);
        return (service, created.Record.ClientId, created.Secret!);
    }

    private static async Task<(PortalOAuthTokenService Service, IPortalTokenIssuer Issuer, string ClientId, string Secret)>
        CreateFirstClassServiceAsync(
            IReadOnlyList<string> allowedGrantTypes,
            IReadOnlyList<string> allowedScopes,
            IReadOnlyList<(string Scope, string[] Permissions)> scopeDefinitions,
            IHttpClientFactory? httpClientFactory = null,
            PortalOAuthClientCredentialsFederationOptions? federationOptions = null)
    {
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);
        var apiKeyStore = new InMemoryAdminApiKeyStore();

        var clientStore = new InMemoryOAuthClientStore();
        var issuerServices = new ServiceCollection()
            .AddSingleton<IOAuthClientStore>(clientStore)
            .AddSingleton<IPortalTokenSourceValidator>(sp => new PortalTokenSourceValidator(sp))
            .BuildServiceProvider();
        var issuer = new PortalTokenIssuer(
            new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: issuerServices);
        var created = await clientStore.CreateAsync(
            new OAuthClientRegistration(
                Name: "etl-worker",
                ClientType: OAuthClientType.Confidential,
                AllowedGrantTypes: allowedGrantTypes,
                RedirectUris: [],
                AllowedScopes: allowedScopes,
                ExpiresAt: null,
                CreatedBy: "test"),
            CancellationToken.None);

        var scopeCatalogue = new InMemoryOAuthScopeCatalogue();
        foreach (var (scope, permissions) in scopeDefinitions)
        {
            await scopeCatalogue.DefineAsync(
                new OAuthScopeDefinition(scope, scope, permissions),
                CancellationToken.None);
        }

        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options
            {
                EnableClientCredentials = true,
                ClientCredentialsFederation = federationOptions ?? new PortalOAuthClientCredentialsFederationOptions(),
            },
        });

        var jwtService = new PortalJwtAccessTokenService(issuer, options);
        var federation = new ClientCredentialsFederationService(httpClientFactory ?? new NullHttpClientFactory(), options);
        var service = new PortalOAuthTokenService(issuer, store, apiKeyStore, clientStore, scopeCatalogue, jwtService, federation, options);
        return (service, issuer, created.Record.ClientId, created.Secret!);
    }

    private static PortalOAuthTokenRequest ClientCredentialsRequest(string? clientSecret)
        => new(
            GrantType: "client_credentials",
            Code: null,
            CodeVerifier: null,
            RedirectUri: null,
            ClientId: "etl-worker",
            RefreshToken: null,
            IncludeRefreshToken: false,
            ClientSecret: clientSecret,
            Scope: null,
            ClientIp: ClientIp);

    private static async Task<(PortalOAuthTokenService Service, IPortalTokenIssuer Issuer, string Secret)> CreateServiceAsync(
        bool enableClientCredentials,
        IReadOnlyList<string>? permissions = null)
    {
        var (service, issuer, secret, _, _) = await CreateKeyBoundServiceAsync(
            enableClientCredentials, permissions);
        return (service, issuer, secret);
    }

    private static async Task<(PortalOAuthTokenService Service, IPortalTokenIssuer Issuer, string Secret, InMemoryAdminApiKeyStore KeyStore, Guid KeyId)>
        CreateKeyBoundServiceAsync(
            bool enableClientCredentials,
            IReadOnlyList<string>? permissions = null,
            DateTimeOffset? keyExpiresAt = null,
            IHttpClientFactory? httpClientFactory = null,
            PortalOAuthClientCredentialsFederationOptions? federationOptions = null)
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        var created = await apiKeyStore.CreateAsync(
            name: "etl-worker",
            permissions: permissions ?? [],
            expiresAt: keyExpiresAt,
            createdBy: "test",
            CancellationToken.None);

        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options
            {
                EnableClientCredentials = enableClientCredentials,
                ClientCredentialsFederation = federationOptions ?? new PortalOAuthClientCredentialsFederationOptions(),
            },
        });

        var services = new ServiceCollection()
            .AddSingleton<IAdminApiKeyStore>(apiKeyStore)
            .AddSingleton<IPortalTokenSourceValidator>(sp => new PortalTokenSourceValidator(sp))
            .BuildServiceProvider();
        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance, serviceProvider: services);
        var store = new PortalOAuthStore(new InMemorySecurityTokenStore(), NullLogger<PortalOAuthStore>.Instance);

        var clientStore = new InMemoryOAuthClientStore();
        var scopeCatalogue = new InMemoryOAuthScopeCatalogue();
        var jwtService = new PortalJwtAccessTokenService(issuer, options);
        var federation = new ClientCredentialsFederationService(httpClientFactory ?? new NullHttpClientFactory(), options);
        var service = new PortalOAuthTokenService(issuer, store, apiKeyStore, clientStore, scopeCatalogue, jwtService, federation, options);
        return (service, issuer, created.Key, apiKeyStore, created.Record.Id);
    }

    [UnitTest]
    public async Task ClientCredentialsFederation_WhenIdpUnreachableOrInvalidJson_LogsWarningWithoutSecret()
    {
        var federation = new PortalOAuthClientCredentialsFederationOptions
        {
            Enabled = true,
            TokenEndpoint = "https://idp.example.test/oauth/token?debug=1",
            RequireHttps = true,
            GrantedRoles = ["viewer"],
        };
        var options = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options { ClientCredentialsFederation = federation },
        });
        var logger = new MockLogger<ClientCredentialsFederationService>();
        var transportService = new ClientCredentialsFederationService(
            new RecordingHttpClientFactory(new RecordingHandler(_ => throw new HttpRequestException("connection refused"))),
            options, logger);
        Assert.Null(await transportService.TryAuthenticateAsync("client-1", "super-secret-value", null, CancellationToken.None));

        var badJsonService = new ClientCredentialsFederationService(
            new RecordingHttpClientFactory(new RecordingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("not-json") })),
            options, logger);
        Assert.Null(await badJsonService.TryAuthenticateAsync("client-1", "super-secret-value", null, CancellationToken.None));

        Assert.Contains(logger.LogCalls, call =>
            call.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning
            && call.Message.Contains("transport_error", StringComparison.Ordinal)
            && !call.Message.Contains("debug=1", StringComparison.Ordinal)
            && !call.Message.Contains("super-secret-value", StringComparison.Ordinal));
        Assert.Contains(logger.LogCalls, call =>
            call.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning
            && call.Message.Contains("invalid_json", StringComparison.Ordinal));
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class RecordingHttpClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(responder(request));
        }
    }
}
