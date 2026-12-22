// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public partial class OidcAuthenticationTests
{
    private const string ActorSessionPath = "/api/v1/auth/session";

    [IntegrationTest]
    [Endpoint("GET /api/v1/auth/session")]
    public async Task NativeActorSession_UsesAssignedWorkActorAndQualifiesPersonalSignIn()
    {
        const string otherIssuer = "https://other-issuer.example.com";
        var settings = CreateEnabledOidcSettings(new()
        {
            ["Authentication:PortalCredentialVerifier:UseOidc"] = "true",
            ["Oidc:TokenValidation:ValidIssuers:0"] = otherIssuer,
            ["Oidc:TokenValidation:ValidAudiences:0"] = TestAudience,
            ["MultiTenancy:Enabled"] = "true",
        });
        using var factory = CreateActorSessionFactory(settings);
        using var client = CreateActorSessionClient(factory);

        Claim[] human = [new("amr", "mfa"), new("tenant_id", "crew-south")];
        var directToken = GenerateActorSessionJwt(claims: human);
        var firstBridgeToken = await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(claims: human));
        var secondBridgeToken = await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(issuer: otherIssuer, claims: human));
        var tenantBridgeToken = await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(claims: [new Claim("amr", "mfa"), new Claim("tenant_id", "crew-north")]));

        using var directResponse = await SendActorSessionAsync(client, directToken, firstBridgeToken);
        var direct = await ReadActorSessionAsync(directResponse);
        Assert.Equal($"bearer:subject:{Uri.EscapeDataString(TestIssuer)}:test-user-id", direct.ActorId);
        Assert.NotNull(direct.PersonalActorId);

        using var firstBridgeResponse = await SendActorSessionAsync(client, firstBridgeToken);
        using var secondBridgeResponse = await SendActorSessionAsync(client, secondBridgeToken);
        using var tenantBridgeResponse = await SendActorSessionAsync(client, tenantBridgeToken);
        var firstBridge = await ReadActorSessionAsync(firstBridgeResponse);
        var secondBridge = await ReadActorSessionAsync(secondBridgeResponse);
        var tenantBridge = await ReadActorSessionAsync(tenantBridgeResponse);
        Assert.Equal("portaltoken:subject:-:test-user-id", firstBridge.ActorId);
        Assert.Equal(firstBridge.ActorId, secondBridge.ActorId);
        Assert.Equal(firstBridge.ActorId, tenantBridge.ActorId);
        Assert.NotNull(firstBridge.PersonalActorId);
        Assert.NotNull(secondBridge.PersonalActorId);
        Assert.NotNull(tenantBridge.PersonalActorId);
        Assert.NotEqual(firstBridge.PersonalActorId, secondBridge.PersonalActorId);
        Assert.NotEqual(firstBridge.PersonalActorId, tenantBridge.PersonalActorId);
        Assert.EndsWith(":tenant:crew-north", tenantBridge.PersonalActorId, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/auth/session")]
    public async Task NativeActorSession_UsesConfiguredUserIdForDirectAndExchangedCredentials()
    {
        var settings = CreateEnabledOidcSettings(new()
        {
            ["Authentication:PortalCredentialVerifier:UseOidc"] = "true",
            ["Oidc:ClaimsMapping:UserIdClaimType"] = "employee_id",
        });
        using var factory = CreateActorSessionFactory(settings);
        using var client = CreateActorSessionClient(factory);

        Claim[] human = [new("employee_id", "crew-42"), new("amr", "mfa")];
        using var directResponse = await SendActorSessionAsync(client, GenerateActorSessionJwt(userId: null, claims: human));
        var bridgeToken = await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(userId: null, claims: human));
        using var bridgeResponse = await SendActorSessionAsync(client, bridgeToken);

        var direct = await ReadActorSessionAsync(directResponse);
        var bridge = await ReadActorSessionAsync(bridgeResponse);
        Assert.Equal($"bearer:subject:{Uri.EscapeDataString(TestIssuer)}:crew-42", direct.ActorId);
        Assert.Equal("portaltoken:subject:-:crew-42", bridge.ActorId);
        Assert.Equal($"bearer:subject:{Uri.EscapeDataString(TestIssuer)}:crew-42:tenant:public", direct.PersonalActorId);
        Assert.Equal($"portaltoken:subject:{Uri.EscapeDataString(TestIssuer)}:crew-42:tenant:public", bridge.PersonalActorId);

        Claim[] machine = [.. human, new("gty", "client-credentials")];
        using var directMachine = await SendActorSessionAsync(client, GenerateActorSessionJwt(userId: null, claims: machine));
        var bridgeMachineToken = await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(userId: null, claims: machine));
        using var bridgeMachine = await SendActorSessionAsync(client, bridgeMachineToken);
        Assert.Null((await ReadActorSessionAsync(directMachine)).PersonalActorId);
        Assert.Null((await ReadActorSessionAsync(bridgeMachine)).PersonalActorId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/auth/session")]
    public async Task NativeActorSession_RejectsUnstableCredentialsAndWithholdsPrivateIdentityFromSharedActors()
    {
        var settings = CreateEnabledOidcSettings(new() { ["Authentication:PortalCredentialVerifier:UseOidc"] = "true" });
        using var factory = CreateActorSessionFactory(settings);
        using var client = CreateActorSessionClient(factory);
        Claim[] human = [new("amr", "mfa")];

        using var anonymous = await client.GetAsync("/api/v1/auth/session");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.True(anonymous.Headers.CacheControl?.NoStore);

        using var noSubject = await SendActorSessionAsync(client, GenerateActorSessionJwt(userId: null));
        Assert.Equal(HttpStatusCode.Forbidden, noSubject.StatusCode);
        Assert.True(noSubject.Headers.CacheControl?.NoStore);

        Claim[] machine = [new("amr", "mfa"), new("gty", "client-credentials")];
        using var machineResponse = await SendActorSessionAsync(client, await IssueActorSessionBridgeAsync(client, GenerateActorSessionJwt(claims: machine)));
        Assert.Null((await ReadActorSessionAsync(machineResponse)).PersonalActorId);

        using var administratorResponse = await SendActorSessionAsync(client, GenerateActorSessionJwt(claims: [.. human, new Claim(ClaimTypes.Role, "admin")]));
        Assert.Null((await ReadActorSessionAsync(administratorResponse)).PersonalActorId);

        using var sharedKeyRequest = new HttpRequestMessage(HttpMethod.Get, ActorSessionPath);
        sharedKeyRequest.Headers.Add("X-API-Key", TestAdminPassword);
        using var sharedKeyResponse = await client.SendAsync(sharedKeyRequest);
        var sharedKey = await ReadActorSessionAsync(sharedKeyResponse);
        Assert.Equal($"apikey:api-key:{ApiKeyAuthenticationHandler.BootstrapAdminActorId:D}", sharedKey.ActorId);
        Assert.Null(sharedKey.PersonalActorId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/auth/session")]
    public async Task NativeActorSession_ProvidesManagedKeyWorkflowActorWithoutPersonalIdentity()
    {
        using var factory = CreateActorSessionFactory(CreateEnabledOidcSettings());
        using var client = CreateActorSessionClient(factory);
        using var scope = factory.Services.CreateScope();
        var keys = scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>();
        var key = await keys.CreateAsync("field-shared", ["read:svc-test-feature"], DateTimeOffset.UtcNow.AddMinutes(5),
            "test", CancellationToken.None);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ActorSessionPath);
            request.Headers.Add("X-API-Key", key.Key);
            using var response = await client.SendAsync(request);
            var session = await ReadActorSessionAsync(response);
            Assert.Equal($"apikey:api-key:{key.Record.Id:D}", session.ActorId);
            Assert.Null(session.PersonalActorId);
        }
        finally
        {
            await keys.RevokeAsync(key.Record.Id, CancellationToken.None);
        }
    }

    private WebApplicationFactory<Program> CreateActorSessionFactory(Dictionary<string, string?> settings)
        => CreateOidcTestFactory(
            builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter, ActorSessionClientIp>()),
            settings);

    private static HttpClient CreateActorSessionClient(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static string GenerateActorSessionJwt(
        string? userId = "test-user-id",
        string issuer = TestIssuer,
        Claim[]? claims = null)
    {
        List<Claim> tokenClaims = [new("name", "Named worker"), new("jti", Guid.NewGuid().ToString()), .. (claims ?? [])];
        if (userId is not null)
        {
            tokenClaims.Add(new Claim("sub", userId));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var token = new JwtSecurityToken(issuer, TestAudience, tokenClaims,
            expires: DateTime.UtcNow.AddMinutes(60),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpResponseMessage> SendActorSessionAsync(
        HttpClient client, string bearer, string? secondaryBearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ActorSessionPath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (secondaryBearer is not null)
        {
            request.Headers.Add("X-Esri-Authorization", $"Bearer {secondaryBearer}");
        }

        return await client.SendAsync(request);
    }

    private static async Task<string> IssueActorSessionBridgeAsync(HttpClient client, string jwt)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "typed-sign-in-name",
            ["password"] = jwt,
            ["client"] = "requestip",
            ["f"] = "json",
        });
        using var response = await client.PostAsync("/sharing/rest/generateToken", form);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.TryGetProperty("token", out var token), json.RootElement.GetRawText());
        return token.GetString()!;
    }

    private static async Task<(string ActorId, string? PersonalActorId)> ReadActorSessionAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var personal = root.TryGetProperty("personalActorId", out var value) ? value.GetString() : null;
        return (root.GetProperty("actorId").GetString()!, personal);
    }

    private sealed class ActorSessionClientIp : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use(async (context, middleware) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    await middleware(context);
                });
                next(app);
            };
    }
}
