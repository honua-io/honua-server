// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.Sharing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.UnitTests.Sharing;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class SharingOAuth2Wave4Tests
{
    [UnitTest]
    public async Task HandleIntrospectAsync_TenantBoundAdmin_CannotIntrospectOtherTenantOrPlatformTokens()
    {
        var tokenOptions = Options.Create(new PortalTokenAuthenticationOptions
        {
            Enabled = true,
            OAuth2 = new PortalOAuth2Options
            {
                Jwt = new PortalOAuthJwtOptions { EnableIntrospection = true },
            },
        });
        var tokenStore = new InMemorySecurityTokenStore();
        var issuer = new PortalTokenIssuer(tokenStore, NullLogger<PortalTokenIssuer>.Instance);
        var jwtService = new PortalJwtAccessTokenService(issuer, tokenOptions);
        var introspectionService = new PortalTokenIntrospectionService(issuer, jwtService, tokenOptions);

        var tenantAToken = await IssueTokenAsync(issuer, "user-a", "tenant-a", ["services:read"]);
        var tenantBToken = await IssueTokenAsync(issuer, "user-b", "tenant-b", ["services:write"]);
        var platformToken = await IssueTokenAsync(issuer, "platform-op", tenantId: null, ["admin"]);

        var tenantAAdmin = CreatePrincipal("admin-a", tenantId: "tenant-a", roles: ["admin"]);
        var platformAdmin = CreatePrincipal("platform-admin", tenantId: null, roles: ["admin", "platform_admin"]);

        using var crossTenant = await ExecuteIntrospectAsync(introspectionService, tokenOptions, tenantAAdmin, tenantBToken);
        crossTenant.RootElement.GetProperty("active").GetBoolean().Should().BeFalse();
        crossTenant.RootElement.TryGetProperty("sub", out _).Should().BeFalse();

        using var platformTarget = await ExecuteIntrospectAsync(introspectionService, tokenOptions, tenantAAdmin, platformToken);
        platformTarget.RootElement.GetProperty("active").GetBoolean().Should().BeFalse();
        platformTarget.RootElement.TryGetProperty("sub", out _).Should().BeFalse();

        using var sameTenant = await ExecuteIntrospectAsync(introspectionService, tokenOptions, tenantAAdmin, tenantAToken);
        sameTenant.RootElement.GetProperty("active").GetBoolean().Should().BeTrue();
        sameTenant.RootElement.GetProperty("sub").GetString().Should().Be("user-a");

        using var platformCaller = await ExecuteIntrospectAsync(introspectionService, tokenOptions, platformAdmin, tenantBToken);
        platformCaller.RootElement.GetProperty("active").GetBoolean().Should().BeTrue();
        platformCaller.RootElement.GetProperty("sub").GetString().Should().Be("user-b");
    }

    private static async Task<string> IssueTokenAsync(
        PortalTokenIssuer issuer,
        string principalId,
        string? tenantId,
        string[] roles)
    {
        var issued = await issuer.IssueAsync(
            new PortalTokenIssueRequest(
                PrincipalId: principalId,
                DisplayName: principalId,
                TenantId: tenantId,
                Roles: roles,
                ClientType: PortalTokenClientType.Ip,
                BindingValue: "203.0.113.10",
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return issued.Token;
    }

    private static ClaimsPrincipal CreatePrincipal(string subject, string? tenantId, string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject) };
        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
    }

    private static async Task<JsonDocument> ExecuteIntrospectAsync(
        PortalTokenIntrospectionService introspectionService,
        IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        ClaimsPrincipal caller,
        string token)
    {
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        var body = Encoding.UTF8.GetBytes("token=" + Uri.EscapeDataString(token));
        var responseStream = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            User = caller,
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = PortalOAuthRoutes.IntrospectPath;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Body = new MemoryStream(body);
        context.Response.Body = responseStream;

        var result = await SharingOAuth2Endpoints.HandleIntrospectAsync(
            context,
            introspectionService,
            tokenOptions,
            NullLogger<SharingRestLog>.Instance);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        responseStream.Position = 0;
        return await JsonDocument.ParseAsync(responseStream);
    }
}
