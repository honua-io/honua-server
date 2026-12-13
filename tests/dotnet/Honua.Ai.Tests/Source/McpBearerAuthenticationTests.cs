// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Security)]
public sealed partial class McpBearerAuthenticationTests(McpBearerAuthenticationTests.BearerHost host)
    : IClassFixture<McpBearerAuthenticationTests.BearerHost>
{
    private const string JsonMediaType = "application/json";
    private const string PublicBaseUrl = "https://mcp.example.com";
    private const string Issuer = "https://idp.example.com";
    private const string SecondIssuer = "https://second-idp.example.com";
    private const string Audience = "honua-mcp-client-id";
    private const string SigningKey = "mcp-bearer-test-signing-key-at-least-32-characters-long";
    private const string OperatorIssuer = "honua-operator-bearer";
    private const string OperatorAudience = "honua-admin-api";
    private const string OperatorSigningKey = "mcp-operator-bearer-test-signing-key-at-least-32-bytes";

    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HttpClient _client = host.Fixture.Client;

    // One host serves every case that uses the default configuration. Each case mints its own tokens and opens
    // its own sessions (at most a few per subject, under the per-principal session cap) and the in-process
    // client has no remote address, so no failed-attempt limit carries from one case to another. The API-key
    // case issues and revokes a key of its own. Cases that need another configuration still own their host.
    public sealed class BearerHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                // Disable the dev-auth bypass so a request is only authenticated by the
                // credential it actually presents — the whole point of this suite.
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Public:BaseUrl", PublicBaseUrl);
                builder.UseSetting("MultiTenancy:Enabled", "true");

                // Reuse the multi-authority OIDC stack — a single generic
                // provider validated against a static symmetric key so tokens can be
                // minted in-process. Issuer/audience/lifetime validation stay at their
                // secure defaults (true).
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
                builder.UseSetting("Oidc:TokenValidation:ValidIssuers:0", SecondIssuer);
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
                builder.UseSetting("Authentication:OperatorBearer:Enabled", "true");
                builder.UseSetting("Authentication:OperatorBearer:SigningKey", OperatorSigningKey);
                builder.UseSetting("Mcp:ServerInitiatedStreamEnabled", "true");
            });

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_InitializeWithValidBearer_IsAcceptedAndBindsAuthenticatedPrincipal()
    {
        // A valid token authenticates the caller: initialize succeeds (not 401) and
        // the resulting session is bound to the token's subject, not the anonymous
        // principal. The binding is observed by presenting the issued session id on a
        // follow-up request that carries NO credential — the anonymous identity does
        // not match the authenticated subject, so the transport returns the A3
        // principal-mismatch error. That mismatch is only possible if the bearer
        // authenticated initialize to a non-anonymous identity.
        var token = CreateToken(subject: "operator-123");

        using var initialize = BuildInitialize(bearer: token);
        var initializeResponse = await _client.SendAsync(initialize);

        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds).Should().BeTrue(
            "a valid bearer authenticates the caller and initialize establishes a session");
        var sessionId = sessionIds!.Single();

        using var followUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: sessionId,
            bearer: null);
        var followUpResponse = await _client.SendAsync(followUp);

        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(followUpResponse);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be(
            "permission_denied",
            "the session was bound to the bearer subject, so an anonymous follow-up is a principal mismatch");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Post_TenantlessBearerToolCall_IsDeniedBeforeToolExecution()
    {
        var token = CreateToken(subject: "operator-123", additionalClaims:
        [
            new Claim("roles", "admin"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""",
            sessionId: null,
            bearer: token);

        var response = await _client.SendAsync(request);

        await AssertTenantAuthenticationRequiredAsync(response);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task Post_TenantlessBearerResourceRead_IsDeniedBeforeHandlerLookup()
    {
        var token = CreateToken(subject: "operator-123", additionalClaims:
        [
            new Claim("roles", "admin"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"honua://services/forbidden-default"}}""",
            sessionId: null,
            bearer: token);

        var response = await _client.SendAsync(request);

        await AssertTenantAuthenticationRequiredAsync(response);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp/")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Post_TrailingSlashTenantlessBearerToolCall_IsDeniedBeforeToolExecution()
    {
        var token = CreateToken(subject: "operator-123", additionalClaims:
        [
            new Claim("roles", "admin"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""",
            sessionId: null,
            bearer: token);
        request.RequestUri = new Uri("/mcp/", UriKind.Relative);

        var response = await _client.SendAsync(request);

        await AssertTenantAuthenticationRequiredAsync(response);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Post_TenantBoundBearerToolCall_UsesResolvedTenantAndSucceeds()
    {
        var token = CreateToken(subject: "operator-123", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("roles", "admin"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""",
            sessionId: null,
            bearer: token);

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Post_BearerUnauthorizedTenantOverride_FailsBeforeEndpointExecution()
    {
        var token = CreateToken("operator-123", additionalClaims:
        [
            new Claim("tid", "tenant-home"),
            new Claim("roles", "user"),
        ]);
        using var request = BuildInitialize(token);
        request.Headers.Add("X-Honua-Tenant", "tenant-target");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        root.GetProperty("id").GetInt32().Should().Be(1);
        root.TryGetProperty("result", out _).Should().BeFalse();
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32000);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("permission_denied");
        error.GetProperty("data").GetProperty("correlationId").GetString().Should().Be(
            response.Headers.GetValues("X-Correlation-ID").Single());
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_AuthorizedTenantOverride_BindsSessionToEffectiveHeaderTenant()
    {
        var token = CreateToken("operator-123", additionalClaims:
        [
            new Claim("tid", "tenant-home"),
            new Claim("roles", "multi_tenant_admin"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var initialize = BuildInitialize(token);
        initialize.Headers.Add("X-Honua-Tenant", "tenant-target");
        var initializeResponse = await _client.SendAsync(initialize);
        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = initializeResponse.Headers.GetValues("Mcp-Session-Id").Single();

        using var claimTenantFollowUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId,
            token);
        var mismatchResponse = await _client.SendAsync(claimTenantFollowUp);

        mismatchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var mismatchDocument = await ReadJsonAsync(mismatchResponse);
        mismatchDocument.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
            .GetString().Should().Be("permission_denied");

        using var targetTenantFollowUp = BuildRpc(
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
            sessionId,
            token);
        targetTenantFollowUp.Headers.Add("X-Honua-Tenant", "tenant-target");
        var ownerResponse = await _client.SendAsync(targetTenantFollowUp);
        ownerResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var ownerDocument = await ReadJsonAsync(ownerResponse);
        ownerDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_OperatorBearer_UsesCompositeValidatorAndCreatesDurableSession()
    {
        // The Honua-issued operator bearer has a different signer/audience than
        // the external IdP token. Re-authenticating it as JwtBearer would return
        // 401; the composite scheme must preserve its validated operator ticket
        // and the issuer that the concrete validator checked for session binding.
        var token = CreateOperatorToken();

        using var initialize = BuildInitialize(bearer: token);
        var response = await _client.SendAsync(initialize);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues).Should().BeTrue();

        using var followUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionValues!.Single(),
            token);
        using var followUpResponse = await _client.SendAsync(followUp);

        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(followUpResponse);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public Task Post_OperatorBearer_WithoutExternalOidcProvider_RemainsAuthenticated_WhenOidcEnabled()
        => AssertOperatorBearerWithoutExternalOidcProviderAsync(oidcEnabled: true);

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public Task Post_OperatorBearer_WithoutExternalOidcProvider_RemainsAuthenticated_WhenOidcDisabled()
        => AssertOperatorBearerWithoutExternalOidcProviderAsync(oidcEnabled: false);

    private static async Task AssertOperatorBearerWithoutExternalOidcProviderAsync(bool oidcEnabled)
    {
        var fixture = CreateOperatorOnlyFixture(oidcEnabled);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient();
            var operatorToken = CreateOperatorToken();

            using var initialize = BuildInitialize(operatorToken);
            using var initializeResponse = await client.SendAsync(initialize);

            initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues).Should().BeTrue();

            using var anonymousFollowUp = BuildRpc(
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
                sessionValues!.Single(),
                bearer: null);
            using var anonymousFollowUpResponse = await client.SendAsync(anonymousFollowUp);
            using var anonymousFollowUpDocument = await ReadJsonAsync(anonymousFollowUpResponse);
            anonymousFollowUpDocument.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
                .GetString().Should().Be("permission_denied",
                    "the operator bearer must bind the session even without an external OIDC provider");

            using var invalidExternal = BuildInitialize(CreateToken(subject: "external-user"));
            using var invalidExternalResponse = await client.SendAsync(invalidExternal);
            invalidExternalResponse.StatusCode.Should().Be(HttpStatusCode.OK,
                "an external bearer remains anonymous when no external authority can validate it");
            var externalSessionId = invalidExternalResponse.Headers.GetValues("Mcp-Session-Id").Single();

            using var externalAnonymousFollowUp = BuildRpc(
                """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
                externalSessionId,
                bearer: null);
            using var externalAnonymousFollowUpResponse = await client.SendAsync(externalAnonymousFollowUp);
            using var externalAnonymousFollowUpDocument = await ReadJsonAsync(externalAnonymousFollowUpResponse);
            externalAnonymousFollowUpDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse();

            async Task AssertOperatorCandidateRejectedAsync(string token)
            {
                using var rejected = BuildInitialize(token);
                using var rejectedResponse = await client.SendAsync(rejected);
                rejectedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a token claiming the operator issuer must fail closed when operator validation fails");
            }

            await AssertOperatorCandidateRejectedAsync(CreateOperatorToken(
                signingKey: "different-operator-signing-key-at-least-32-bytes-long"));
            await AssertOperatorCandidateRejectedAsync(CreateOperatorToken(expiresInMinutes: -10));

            using var anonymousInitialize = BuildInitialize(bearer: null);
            using var anonymousInitializeResponse = await client.SendAsync(anonymousInitialize);
            anonymousInitializeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
                "no-credential MCP discovery remains available");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_BearerWithoutDurableActor_IsDeniedWithoutSession()
    {
        var token = CreateToken(subject: null, additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("client_id", "machine-client"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var initialize = BuildInitialize(bearer: token);

        var response = await _client.SendAsync(initialize);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
        using var document = await ReadJsonAsync(response);
        document.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
            .GetString().Should().Be("permission_denied");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Operation(Operations.Security)]
    public async Task FeatureServerQuery_BearerWithoutTenant_IsRejectedBeforeDefaultSchema()
    {
        var token = CreateToken(
            "tenantless-subject",
            additionalClaims: [new Claim("scope", "honua.mcp.full")]);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/rest/services/tenant-leak-probe/FeatureServer/0/query?where=1%3D1&f=json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.WwwAuthenticate.Should().Contain(challenge => challenge.Scheme == "Bearer");
        using var document = await ReadJsonAsync(response);
        document.RootElement.TryGetProperty("features", out _).Should().BeFalse();
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(499);
        var correlationId = response.Headers.GetValues("X-Correlation-ID").Single();
        correlationId.Should().NotBeNullOrWhiteSpace();
        var details = error.GetProperty("details").EnumerateArray().Select(detail => detail.GetString());
        details.Should().Contain("Code: authentication_required");
        details.Should().Contain($"CorrelationId: {correlationId}");
    }

    private static async Task AssertTenantAuthenticationRequiredAsync(HttpResponseMessage response)
    {
        // Tenant middleware rejects before MCP dispatch. This is a JSON-RPC authorization
        // error, not a tool result, and must retain the shared tenant-denial contract.
        response.Headers.WwwAuthenticate.Should().Contain(challenge =>
            challenge.Scheme == "Bearer" &&
            challenge.Parameter == "resource_metadata=\"" + PublicBaseUrl + "/.well-known/oauth-protected-resource/mcp\"");
        await AssertTenantDenialRpcErrorAsync(response);
    }

    private static async Task AssertTenantDenialRpcErrorAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        root.GetProperty("id").GetInt32().Should().Be(1);
        root.TryGetProperty("result", out _).Should().BeFalse();
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32000);
        error.GetProperty("message").GetString().Should().Be("Authentication with a tenant claim is required.");
        var data = error.GetProperty("data");
        data.GetProperty("code").GetString().Should().Be("authentication_required");
        data.GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
        data.GetProperty("correlationId").GetString().Should().Be(
            response.Headers.GetValues("X-Correlation-ID").Single());
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Session_SameSubjectAcrossIssuerOrTenant_CannotPostStreamOrDelete()
    {
        var owner = CreateToken("shared-subject", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var initialize = BuildInitialize(owner);
        var initializeResponse = await _client.SendAsync(initialize);
        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = initializeResponse.Headers.GetValues("Mcp-Session-Id").Single();

        var mismatches = new[]
        {
            CreateToken("shared-subject", issuer: SecondIssuer, additionalClaims:
            [
                new Claim("tid", "tenant-a"),
                new Claim("scope", "honua.mcp.full"),
            ]),
            CreateToken("shared-subject", additionalClaims:
            [
                new Claim("tid", "tenant-b"),
                new Claim("scope", "honua.mcp.full"),
            ]),
        };

        foreach (var mismatch in mismatches)
        {
            using var post = BuildRpc(
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
                sessionId,
                mismatch);
            var postResponse = await _client.SendAsync(post);
            postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var postDocument = await ReadJsonAsync(postResponse);
            postDocument.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
                .GetString().Should().Be("permission_denied");

            using var stream = new HttpRequestMessage(HttpMethod.Get, "/mcp");
            stream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mismatch);
            stream.Headers.Add("Mcp-Session-Id", sessionId);
            stream.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            var streamResponse = await _client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
            streamResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var delete = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
            delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mismatch);
            delete.Headers.Add("Mcp-Session-Id", sessionId);
            var deleteResponse = await _client.SendAsync(delete);
            deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var ownerDelete = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        ownerDelete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        ownerDelete.Headers.Add("Mcp-Session-Id", sessionId);
        var ownerDeleteResponse = await _client.SendAsync(ownerDelete);
        ownerDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "mismatched issuer and tenant attempts must not terminate the owner's live session");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Session_SameActorWithDifferentAuthorizationCeiling_CannotPostStreamOrDelete()
    {
        var owner = CreateToken("shared-subject", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("roles", "admin"),
            new Claim("groups", "workspace-a"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        var lowerAuthority = CreateToken("shared-subject", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("roles", "user"),
            new Claim("groups", "workspace-b"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        using var initialize = BuildInitialize(owner);
        var initializeResponse = await _client.SendAsync(initialize);
        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = initializeResponse.Headers.GetValues("Mcp-Session-Id").Single();

        using var post = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId,
            lowerAuthority);
        var postResponse = await _client.SendAsync(post);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var postDocument = await ReadJsonAsync(postResponse);
        postDocument.RootElement.GetProperty("error").GetProperty("data").GetProperty("code")
            .GetString().Should().Be("permission_denied");

        using var stream = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        stream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lowerAuthority);
        stream.Headers.Add("Mcp-Session-Id", sessionId);
        stream.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var streamResponse = await _client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
        streamResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lowerAuthority);
        delete.Headers.Add("Mcp-Session-Id", sessionId);
        var deleteResponse = await _client.SendAsync(delete);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var ownerDelete = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        ownerDelete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        ownerDelete.Headers.Add("Mcp-Session-Id", sessionId);
        var ownerDeleteResponse = await _client.SendAsync(ownerDelete);
        ownerDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "a lower-authority credential must not terminate the owner's live session");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [Endpoint("DELETE /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Session_ReplayProtectionEnabled_BearerContinuesItsSessionAcrossRequestsAndRefresh()
    {
        // Under the default token replay protection a stateful bearer
        // client must run initialize -> tools/list -> tools/call on one session and keep
        // that session when it refreshes its access token, while a reused token stays a
        // replay everywhere else and other principals, tenants and scopes stay refused.
        var fixture = CreateReplayProtectedFixture();
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient();
            Claim[] authority =
            [
                new Claim("tid", "tenant-a"),
                new Claim("roles", "admin"),
                new Claim("scope", "honua.mcp.full"),
            ];
            var token = CreateToken("replay-owner", additionalClaims: authority);
            var sessionId = await OpenSessionAsync(client, token);

            const string toolsList = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";
            const string toolsCall =
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""";
            await AssertSessionRequestSucceedsAsync(client, toolsList, sessionId, token,
                "the initialize token must continue its own session");
            var callResult = await AssertSessionRequestSucceedsAsync(client, toolsCall, sessionId, token,
                "a tool call on the session reuses the same token");
            callResult.GetProperty("isError").GetBoolean().Should().BeFalse();
            await AssertSessionRequestSucceedsAsync(client, toolsList, sessionId, token,
                "the bound token keeps continuing the session");

            // Reuse outside the session the token is bound to is still a replay.
            using (var sessionless = BuildRpc(toolsList, sessionId: null, bearer: token))
            using (var sessionlessResponse = await client.SendAsync(sessionless))
            {
                sessionlessResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a reused token without its session is a replay");
            }

            using (var reinitialize = BuildInitialize(token))
            using (var reinitializeResponse = await client.SendAsync(reinitialize))
            {
                reinitializeResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a reused token cannot mint a new session");
            }

            using (var foreignSession = BuildRpc(toolsList, sessionId: "not-the-bound-session", bearer: token))
            using (var foreignSessionResponse = await client.SendAsync(foreignSession))
            {
                foreignSessionResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a reused token presented with another session id is a replay");
            }

            // A refreshed access token (new jti, identical authority) continues the session
            // and is itself reusable on it.
            var refreshed = CreateToken("replay-owner", additionalClaims: authority);
            await AssertSessionRequestSucceedsAsync(client, toolsList, sessionId, refreshed,
                "a refreshed token with the same authority keeps the session");
            await AssertSessionRequestSucceedsAsync(client, toolsCall, sessionId, refreshed,
                "the refreshed token is bound to the session it continued");

            // A different principal, tenant, or narrower scope still cannot use the session.
            var intruders = new (string Token, string Because)[]
            {
                (CreateToken("replay-intruder", additionalClaims: authority), "a different principal"),
                (CreateToken("replay-owner", additionalClaims:
                [
                    new Claim("tid", "tenant-b"),
                    new Claim("roles", "admin"),
                    new Claim("scope", "honua.mcp.full"),
                ]), "a different tenant"),
                (CreateToken("replay-owner", additionalClaims:
                [
                    new Claim("tid", "tenant-a"),
                    new Claim("roles", "admin"),
                    new Claim("scope", "honua.mcp.read"),
                ]), "a narrower scope"),
            };
            foreach (var (intruder, because) in intruders)
            {
                using var request = BuildRpc(toolsList, sessionId, intruder);
                using var response = await client.SendAsync(request);
                response.StatusCode.Should().Be(HttpStatusCode.OK, because);
                using var document = await ReadJsonAsync(response);
                document.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
                    .Should().Be("permission_denied", $"{because} must not use the owner's session");
            }

            using var delete = BuildDelete(sessionId, token);
            using var deleteResponse = await client.SendAsync(delete);
            deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
                "the owner's bound token terminates its own session");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/session")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ReplayProtectionEnabled_BearerReusedOnHttpApi_IsAdmittedWithinLifetimeAndReplaysAcrossSurfaces()
    {
        // Under the default token replay protection an ordinary REST
        // client reuses its access token for the token's lifetime, while a token admitted
        // on one surface is still a replay on the other: an HTTP API token cannot open an
        // MCP session and an MCP session's token cannot be replayed against the HTTP API.
        var fixture = CreateReplayProtectedFixture();
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient();
            Claim[] authority =
            [
                new Claim("tid", "tenant-a"),
                new Claim("roles", "admin"),
                new Claim("scope", "honua.mcp.full"),
            ];

            var restToken = CreateToken("reuse-owner", additionalClaims: authority);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                using var request = BuildPackageFamiliesRequest(restToken);
                using var response = await client.SendAsync(request);
                response.StatusCode.Should().Be(HttpStatusCode.OK,
                    $"request {attempt} reuses a still-valid access token on the HTTP API: {await response.Content.ReadAsStringAsync()}");
            }

            using (var crossSurface = BuildInitialize(restToken))
            using (var crossSurfaceResponse = await client.SendAsync(crossSurface))
            {
                crossSurfaceResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a token admitted on the HTTP API is a replay when presented to open an MCP session");
            }

            var mcpToken = CreateToken("reuse-owner", additionalClaims: authority);
            var sessionId = await OpenSessionAsync(client, mcpToken);
            await AssertSessionRequestSucceedsAsync(client, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
                sessionId, mcpToken, "the MCP token continues its own session");

            using (var replayed = BuildPackageFamiliesRequest(mcpToken))
            using (var replayedResponse = await client.SendAsync(replayed))
            {
                replayedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                    "a token bound to an MCP session is a replay on the HTTP API");
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    internal static HttpRequestMessage BuildPackageFamiliesRequest(string bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/console/session");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    [InterfaceOperation(TestProtocols.Mcp, "server/discover")]
    public async Task Post_WithInvalidSignatureBearer_Returns401WithChallengeAndStructuredError(bool modern)
    {
        // A token signed with the wrong key fails signature validation. A presented
        // token that fails validation is an RFC 6750 invalid_token rejection: HTTP 401
        // with the RFC 9728 WWW-Authenticate challenge and an MCP-structured body.
        var token = CreateToken(subject: "operator-123", signingKey: "a-different-wrong-signing-key-also-32-characters");

        using var request = modern
            ? McpModernBearerAuthenticationTests.BuildModernDiscovery(token)
            : BuildInitialize(bearer: token);
        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        response.Headers.TryGetValues("WWW-Authenticate", out var challenges).Should().BeTrue(
            "an OAuth 2.1 resource server signals rejection with a WWW-Authenticate challenge");
        var challenge = string.Join(" ", challenges!);
        challenge.Should().Contain("Bearer");
        challenge.Should().Contain(
            "resource_metadata=",
            "RFC 9728 section 5.1 points the client at the protected-resource metadata");

        using var document = await ReadJsonAsync(response);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("message").GetString().Should().Contain("X-API-Key").And.Contain("administrator")
            .And.Contain("Authorization: Bearer").And.Contain("identity provider");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("unauthenticated");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Post_WithExpiredBearer_Returns401()
    {
        var token = CreateToken(subject: "operator-123", lifetime: TimeSpan.FromMinutes(-30));

        using var request = BuildInitialize(bearer: token);
        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var document = await ReadJsonAsync(response);
        document.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be("unauthenticated");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Post_WithTokenForDifferentAudience_Returns401()
    {
        // Audience validation binds the token to this resource: a token minted for a
        // different audience (a different client/resource) must be rejected even
        // though its signature, issuer, and lifetime are all valid.
        var token = CreateToken(subject: "operator-123", audience: "some-other-resource");

        using var request = BuildInitialize(bearer: token);
        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var document = await ReadJsonAsync(response);
        document.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be("unauthenticated");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Post_WithTokenFromUnknownIssuer_Returns401BeforeTenantResolution()
    {
        var token = CreateToken(subject: "operator-123", issuer: "https://unknown-idp.example.com");
        using var request = BuildInitialize(bearer: token);

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().Contain(header =>
            string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_WithoutBearer_AnonymousHandshakeStillSucceeds()
    {
        // The change is additive: with no Authorization header the anonymous
        // initialize/tools-list handshake keeps working exactly as before, and the
        // anonymous session accepts follow-up requests without a principal mismatch.
        using var initialize = BuildInitialize(bearer: null);
        var initializeResponse = await _client.SendAsync(initialize);

        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds).Should().BeTrue();
        var sessionId = sessionIds!.Single();

        using var followUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: sessionId,
            bearer: null);
        var followUpResponse = await _client.SendAsync(followUp);

        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(followUpResponse);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "an anonymous session accepts the same anonymous caller");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Post_AnonymousToolCallWithTenantHeader_FailsClosedBeforeToolExecution()
    {
        // Tenant resolvability is not authority. A caller presenting no credential at
        // all, but a well-formed X-Honua-Tenant header that tenant resolution would
        // otherwise honour, must still be denied at the tool boundary — authentication
        // is decided before tenant selection, and an anonymous principal can never be
        // widened by a client-supplied tenant.
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""",
            sessionId: null,
            bearer: null);
        request.Headers.Add("X-Honua-Tenant", "tenant-target");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue(
            "an unauthenticated caller must not execute a tool however the tenant resolves");
        result.GetProperty("structuredContent").GetProperty("code").GetString()
            .Should().Be("unauthenticated");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_InitializeWithBearerAndApiKey_PrefersBearerPrincipalBinding()
    {
        // When both credentials are present, bearer auth is the effective
        // authentication path for this endpoint. The resulting session should be
        // bearer-bound, so a follow-up request that presents only the API key gets
        // a principal-mismatch error instead of being silently treated as the
        // same authenticated caller.
        var token = CreateToken(subject: "shared-user");

        using var initialize = BuildInitialize(token, apiKey: "test-admin-key");
        var initializeResponse = await _client.SendAsync(initialize);

        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds).Should().BeTrue(
            "a bearer-authenticated initialize should establish a session");
        var sessionId = sessionIds!.Single();

        using var followUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: sessionId,
            bearer: null,
            apiKey: "test-admin-key");
        var followUpResponse = await _client.SendAsync(followUp);

        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var followUpDocument = await ReadJsonAsync(followUpResponse);
        var error = followUpDocument.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be(
            "permission_denied");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Post_InitializeWithApiKeyAndFollowUpBearerRequiresReauthentication()
    {
        // The same identity values on a different auth scheme do not get to
        // continue a session created from API key auth. This blocks silent
        // cross-scheme session rebinding.
        using var initialize = BuildInitialize(bearer: null, apiKey: "test-admin-key");
        var initializeResponse = await _client.SendAsync(initialize);

        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds).Should().BeTrue(
            "an API-key authenticated initialize should establish a session");
        var sessionId = sessionIds!.Single();

        var token = CreateToken(subject: "admin");
        using var followUp = BuildRpc(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: sessionId,
            bearer: token,
            apiKey: null);
        var followUpResponse = await _client.SendAsync(followUp);

        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var followUpDocument = await ReadJsonAsync(followUpResponse);
        var error = followUpDocument.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be(
            "permission_denied");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Post_ToolCallAfterSessionApiKeyIsRevoked_Returns401EchoingRequestId()
    {
        var keyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var issued = await keyStore.CreateAsync(
            "mcp-revocation-test",
            ["admin:*"],
            expiresAt: null,
            createdBy: "test-operator",
            CancellationToken.None);

        using var initialize = BuildInitialize(bearer: null, apiKey: issued.Key);
        using var initializeResponse = await _client.SendAsync(initialize);
        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionId = initializeResponse.Headers.GetValues("Mcp-Session-Id").Single();

        await keyStore.RevokeAsync(issued.Record.Id, CancellationToken.None);

        using var toolCall = BuildRpc(
            """{"jsonrpc":"2.0","id":"revoked-key-call","method":"tools/call","params":{"name":"honua_list_capabilities","arguments":{}}}""",
            sessionId,
            bearer: null,
            apiKey: issued.Key);
        using var response = await _client.SendAsync(toolCall);

        var (_, requestId) = await AssertRejectedApiKeyAsync(response);
        requestId.Should().Be("revoked-key-call", "a JSON-RPC authentication error must resolve the client's pending request");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ToolsListWithRevokedOrUnknownApiKey_Returns401NotAnonymousDiscovery()
    {
        var keyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var issued = await keyStore.CreateAsync(
            "mcp-revoked-discovery-test",
            ["admin:*"],
            expiresAt: null,
            createdBy: "test-operator",
            CancellationToken.None);
        await keyStore.RevokeAsync(issued.Record.Id, CancellationToken.None);
        const string toolsList = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

        using var revokedRequest = BuildRpc(toolsList, sessionId: null, bearer: null, apiKey: issued.Key);
        using var unknownRequest = BuildRpc(toolsList, sessionId: null, bearer: null, apiKey: "hnua_unknown-key");
        using var malformedRequest = BuildRpc(toolsList, sessionId: null, bearer: null, apiKey: "not a key");
        using var anonymousRequest = BuildRpc(toolsList, sessionId: null, bearer: null);
        using var revoked = await _client.SendAsync(revokedRequest);
        using var unknown = await _client.SendAsync(unknownRequest);
        using var malformed = await _client.SendAsync(malformedRequest);
        using var anonymous = await _client.SendAsync(anonymousRequest);

        var (revokedMessage, _) = await AssertRejectedApiKeyAsync(revoked);
        var (unknownMessage, _) = await AssertRejectedApiKeyAsync(unknown);
        var (malformedMessage, _) = await AssertRejectedApiKeyAsync(malformed);
        unknownMessage.Should().Be(revokedMessage, "the answer must not reveal whether a key ever existed");
        malformedMessage.Should().Be(revokedMessage);
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK, "a request with no credential keeps anonymous discovery");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ChunkedBodyWithRefusedApiKey_Returns401EchoingRequestId()
    {
        using var request = BuildRpc(
            """{"jsonrpc":"2.0","id":"chunked-call","method":"tools/list"}""",
            sessionId: null,
            bearer: null,
            apiKey: "hnua_unknown-key");
        request.Content = new UnknownLengthContent(await request.Content!.ReadAsByteArrayAsync(), JsonMediaType);

        using var response = await _client.SendAsync(request);

        var (_, requestId) = await AssertRejectedApiKeyAsync(response);
        requestId.Should().Be("chunked-call", "a body without Content-Length still names the pending request");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ChunkedBodyOverProbeLimitWithRefusedApiKey_Returns401WithNullId()
    {
        var padding = new string('x', 64 * 1024);
        var body = $$$"""{"jsonrpc":"2.0","id":"oversized-call","method":"tools/list","params":{"padding":"{{{padding}}}"}}""";
        using var request = BuildRpc(body, sessionId: null, bearer: null, apiKey: "hnua_unknown-key");
        request.Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(body), JsonMediaType);

        using var response = await _client.SendAsync(request);

        var (_, requestId) = await AssertRejectedApiKeyAsync(response);
        requestId.Should().BeNull("the probe never reads past its limit");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ValidBearerWithRefusedApiKey_Returns401()
    {
        var token = CreateToken("operator-123");
        const string toolsList = """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""";

        using var bearerOnly = BuildRpc(toolsList, sessionId: null, bearer: token);
        using var bearerOnlyResponse = await _client.SendAsync(bearerOnly);
        bearerOnlyResponse.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, "the bearer alone is valid");

        using var withRefusedKey = BuildRpc(toolsList, sessionId: null, bearer: token, apiKey: "hnua_unknown-key");
        using var response = await _client.SendAsync(withRefusedKey);

        await AssertRejectedApiKeyAsync(response);
    }

    // A body whose length is not known up front goes out chunked, without Content-Length.
    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly byte[] _body;

        public UnknownLengthContent(byte[] body, string mediaType)
        {
            _body = body;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(_body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static async Task<(string Message, string? RequestId)> AssertRejectedApiKeyAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().NotBeEmpty();
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
        using var document = await ReadJsonAsync(response);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("unauthenticated");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
        var id = document.RootElement.GetProperty("id");
        return (error.GetProperty("message").GetString()!, id.ValueKind == JsonValueKind.Null ? null : id.ToString());
    }

    // ---- Session matrix: GET/SSE and DELETE cells -----------------------
    // The issue requires POST, GET/SSE and DELETE to each cover anonymous, valid,
    // unknown/expired, cross-scheme, cross-issuer and cross-tenant callers. POST
    // covered every case and GET/DELETE covered only the cross-issuer/cross-tenant
    // legs, so the anonymous, unknown-well-formed-id, expired and cross-scheme cells
    // below were the untested half of the matrix. Every one of them is a case where
    // a caller reaches a session it does not own.

    [IntegrationTest]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Session_AnonymousCaller_CannotStreamOrDeleteBearerOwnedSession()
    {
        // Anonymous is not a principal: with no credential at all there is no durable
        // actor to key a session on, so the stream and the terminate must both be
        // refused before the session is even looked up. Tenant resolvability is not
        // authority, and neither is knowing a session id.
        var owner = CreateToken("stream-owner", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        var sessionId = await OpenSessionAsync(_client, owner);

        using var stream = BuildStream(sessionId, bearer: null);
        using var streamResponse = await _client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
        streamResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an anonymous caller has no durable actor and must never read another principal's SSE stream");

        using var delete = BuildDelete(sessionId, bearer: null);
        using var deleteResponse = await _client.SendAsync(delete);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an anonymous caller must never terminate another principal's session");

        // The owner's session survived both attempts.
        using var ownerDelete = BuildDelete(sessionId, owner);
        using var ownerDeleteResponse = await _client.SendAsync(ownerDelete);
        ownerDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Session_ApiKeyCaller_CannotStreamOrDeleteBearerOwnedSession()
    {
        // Cross-scheme: an API-key principal is a different canonical actor
        // than a bearer principal even when the underlying display/subject value
        // matches, and it must not silently rebind onto a bearer-owned session. POST
        // proved this; GET/SSE and DELETE did not.
        var owner = CreateToken("admin", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("scope", "honua.mcp.full"),
        ]);
        var sessionId = await OpenSessionAsync(_client, owner);

        using var stream = BuildStream(sessionId, bearer: null, apiKey: "test-admin-key");
        using var streamResponse = await _client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
        streamResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an API-key principal must not read a bearer-owned SSE stream even when the name matches");

        using var delete = BuildDelete(sessionId, bearer: null, apiKey: "test-admin-key");
        using var deleteResponse = await _client.SendAsync(delete);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an API-key principal must not terminate a bearer-owned session");

        using var ownerDelete = BuildDelete(sessionId, owner);
        using var ownerDeleteResponse = await _client.SendAsync(ownerDelete);
        ownerDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("GET /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Get_UnknownWellFormedSessionId_IsRefusedWithoutOpeningAStream()
    {
        // The existing GET coverage sent no session header at all. A well-formed but
        // unknown id is the interesting case: POST may serve it statelessly when the
        // opt-in Mcp:StatelessSessionFallback is on, but GET has no stateless fallback
        // and must refuse rather than open a stream.
        var token = CreateToken("stream-owner", additionalClaims:
        [
            new Claim("tid", "tenant-a"),
            new Claim("scope", "honua.mcp.full"),
        ]);

        using var stream = BuildStream($"mcp-{Guid.NewGuid():N}", token);
        using var response = await _client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "GET has no stateless fallback: an unknown session id cannot open an event stream");
    }

    [IntegrationTest]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Session_ExpiredSession_CannotBeStreamedOrDeletedByItsOwner()
    {
        // Idle expiry was proven only as a session-manager unit case. At the transport
        // boundary an expired session must read as unknown on both verbs — including
        // for the original owner, whose credential is still perfectly valid.
        var fixture = CreateShortIdleSessionFixture();
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient();
            var owner = CreateToken("expiry-owner", additionalClaims:
            [
                new Claim("tid", "tenant-a"),
                new Claim("scope", "honua.mcp.full"),
            ]);
            var streamSessionId = await OpenSessionAsync(client, owner);
            var deleteSessionId = await OpenSessionAsync(client, owner);

            // Outlive the configured idle timeout.
            await Task.Delay(TimeSpan.FromSeconds(2));

            using var stream = BuildStream(streamSessionId, owner);
            using var streamResponse = await client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
            streamResponse.StatusCode.Should().Be(HttpStatusCode.NotFound,
                "an idle-expired session must not open a stream even for its own owner");

            using var delete = BuildDelete(deleteSessionId, owner);
            using var deleteResponse = await client.SendAsync(delete);
            deleteResponse.StatusCode.Should().Be(HttpStatusCode.NotFound,
                "an idle-expired session is unknown, not owned");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<string> OpenSessionAsync(HttpClient client, string bearer)
    {
        using var initialize = BuildInitialize(bearer);
        using var response = await client.SendAsync(initialize);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return response.Headers.GetValues("Mcp-Session-Id").Single();
    }

    private static async Task<JsonElement> AssertSessionRequestSucceedsAsync(
        HttpClient client,
        string body,
        string sessionId,
        string bearer,
        string because)
    {
        using var request = BuildRpc(body, sessionId, bearer);
        using var response = await client.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}; body: {payload}");
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse($"{because}; body: {payload}");
        return document.RootElement.GetProperty("result").Clone();
    }

    private static HttpRequestMessage BuildStream(string sessionId, string? bearer, string? apiKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (apiKey is not null)
        {
            request.Headers.Add("X-API-Key", apiKey);
        }

        request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return request;
    }

    private static HttpRequestMessage BuildDelete(string sessionId, string? bearer, string? apiKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (apiKey is not null)
        {
            request.Headers.Add("X-API-Key", apiKey);
        }

        request.Headers.Add("Mcp-Session-Id", sessionId);
        return request;
    }

    private static WebAppFixture CreateShortIdleSessionFixture()
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("MultiTenancy:Enabled", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Public:BaseUrl", PublicBaseUrl);
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
                builder.UseSetting("Mcp:ServerInitiatedStreamEnabled", "true");
                builder.UseSetting("Mcp:SessionIdleTimeout", "00:00:01");
            });

    internal static WebAppFixture CreateReplayProtectedFixture()
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("MultiTenancy:Enabled", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Public:BaseUrl", PublicBaseUrl);
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "true");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
            });

    internal static string CreateToken(
        string? subject,
        string issuer = Issuer,
        string audience = Audience,
        string signingKey = SigningKey,
        TimeSpan? lifetime = null,
        IReadOnlyList<Claim>? additionalClaims = null,
        string? tokenId = null)
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>();
        if (tokenId != string.Empty)
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Jti, tokenId ?? Guid.NewGuid().ToString()));
        }
        if (!string.IsNullOrWhiteSpace(subject))
        {
            claims.Insert(0, new Claim("sub", subject));
            claims.Add(new Claim("name", "Bearer Test User"));
        }

        if (additionalClaims is not null)
        {
            claims.AddRange(additionalClaims);
        }

        // notBefore is intentionally omitted: for the expired-token case a negative
        // expiry would fall before any non-null notBefore and the JwtSecurityToken
        // constructor rejects that (IDX12401). Lifetime validation keys off expiry.
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.Add(lifetime ?? TimeSpan.FromHours(1)),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string CreateOperatorToken(
        string signingKey = OperatorSigningKey,
        int expiresInMinutes = 10,
        string? tenantId = "tenant-a")
    {
        Claim[] tenantClaims = tenantId is null ? [] : [new Claim("tid", tenantId)];
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: OperatorIssuer,
            audience: OperatorAudience,
            claims:
            [
                new Claim("sub", "operator-1"),
                .. tenantClaims,
                new Claim("roles", "admin"),
                new Claim("scope", "honua.mcp.full"),
            ],
            expires: DateTime.UtcNow.AddMinutes(expiresInMinutes),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static WebAppFixture CreateOperatorOnlyFixture(bool oidcEnabled)
    {
        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("MultiTenancy:Enabled", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-admin-key");
                builder.UseSetting("Public:BaseUrl", PublicBaseUrl);
                builder.UseSetting("Oidc:Enabled", oidcEnabled ? "true" : "false");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
                builder.UseSetting("Oidc:Generic:Enabled", oidcEnabled ? "true" : "false");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
                builder.UseSetting("Authentication:OperatorBearer:Enabled", "true");
                builder.UseSetting("Authentication:OperatorBearer:SigningKey", OperatorSigningKey);
                builder.UseSetting("Mcp:ServerInitiatedStreamEnabled", "true");
            });

        if (oidcEnabled)
        {
            fixture.ReplaceService<IOptions<OidcAuthenticationOptions>>(
                Options.Create(new OidcAuthenticationOptions { Enabled = true }));
        }

        return fixture;
    }

    internal static HttpRequestMessage BuildInitialize(string? bearer, string? apiKey = null) => BuildRpc(
        """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
            "protocolVersion":"2025-06-18",
            "capabilities":{},
            "clientInfo":{"name":"honua-tests","version":"1.0.0"}
        }}
        """,
        sessionId: null,
        bearer: bearer,
        apiKey: apiKey);

    internal static HttpRequestMessage BuildRpc(
        string body,
        string? sessionId,
        string? bearer,
        string? apiKey = null)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);

        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = content };
        if (sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (apiKey is not null)
        {
            request.Headers.Add("X-API-Key", apiKey);
        }

        return request;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }
}
