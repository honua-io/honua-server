// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed class PortalJwtAccessTokenRequestTests
{
    private static readonly PortalTokenBinding UnboundRequest = new(Referer: null, ClientIp: null);

    [UnitTest]
    public async Task HandleAuthenticate_JwtAccessToken_AuthenticatesUntilItsReferenceIsRevoked()
    {
        await using var services = CreateServices();
        var jwt = await IssueJwtAsync(services);

        var accepted = await AuthenticateAsync(services, jwt);
        accepted.Result.Succeeded.Should().BeTrue();
        accepted.Result.Principal!.Identity!.Name.Should().Be("field-user");

        await services.GetRequiredService<PortalOAuthRevocationService>().RevokeAsync(jwt, null, CancellationToken.None);
        (await AuthenticateAsync(services, jwt)).Result.Succeeded.Should().BeFalse();
    }

    [UnitTest]
    public async Task HandleAuthenticate_JwtAccessToken_BindsLiveStreamsToTheRevocableReference()
    {
        await using var services = CreateServices();
        var jwt = await IssueJwtAsync(services);
        var reference = await services.GetRequiredService<PortalJwtAccessTokenService>().TryReadReferenceAsync(jwt);

        var (_, context) = await AuthenticateAsync(services, jwt);

        context.Features.Get<LiveStreamCredentialFeature>()!.Credential
            .Should().Be(new LiveStreamCredential("PortalToken", LiveStreamInvalidation.Hash(reference!)));
    }

    [UnitTest]
    public async Task HandleAuthenticate_JwtWithChangedSignature_IsRefused()
    {
        await using var services = CreateServices();
        var jwt = await IssueJwtAsync(services);
        var signatureStart = jwt.LastIndexOf('.') + 1;
        var changed = jwt[..signatureStart] + (jwt[signatureStart] == 'A' ? 'B' : 'A') + jwt[(signatureStart + 1)..];

        (await AuthenticateAsync(services, changed)).Result.Succeeded.Should().BeFalse();
    }

    [UnitTest]
    public async Task ExchangeAsync_JwtAccessToken_IssuesTokenForTheSamePrincipal()
    {
        await using var services = CreateServices();
        var jwt = await IssueJwtAsync(services);

        var exchange = await services.GetRequiredService<IPortalTokenIssuer>().ExchangeAsync(
            new PortalTokenExchangeRequest(jwt, UnboundRequest, null, null, DateTimeOffset.UtcNow.AddMinutes(5)),
            CancellationToken.None);

        exchange.Should().NotBeNull();
        exchange!.PrincipalId.Should().Be("field-user");
    }

    [UnitTheory]
    [InlineData("aws:secretsmanager:prod/honua/portal-jwt-key")]
    [InlineData("azure:keyvault:https://vault.example/secrets/portal-jwt")]
    public void JwtEnabled_WhenSigningKeyIsUnresolvedExternalSecretReference_IsFalse(string reference)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecurityTokenStore, InMemorySecurityTokenStore>();
        services.AddSingleton<IPortalTokenIssuer, PortalTokenIssuer>();
        services.AddSingleton<PortalJwtAccessTokenService>();
        services.Configure<PortalTokenAuthenticationOptions>(options =>
        {
            options.OAuth2.Jwt.EnableJwtAccessTokens = true;
            options.OAuth2.Jwt.SigningKey = reference;
        });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<PortalJwtAccessTokenService>().JwtEnabled.Should().BeFalse();
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecurityTokenStore, InMemorySecurityTokenStore>();
        services.AddSingleton<IPortalTokenIssuer, PortalTokenIssuer>();
        services.AddSingleton<PortalJwtAccessTokenService>();
        services.AddSingleton<PortalOAuthStore>();
        services.AddSingleton<PortalOAuthRevocationService>();
        services.Configure<PortalTokenAuthenticationOptions>(static options =>
        {
            options.OAuth2.Jwt.EnableJwtAccessTokens = true;
            options.OAuth2.Jwt.SigningKey = "jwt-request-test-signing-key-0123456789-abcdef";
        });
        services.AddAuthentication(PortalTokenAuthenticationExtensions.PortalTokenScheme)
            .AddScheme<AuthenticationSchemeOptions, PortalTokenAuthenticationHandler>(
                PortalTokenAuthenticationExtensions.PortalTokenScheme, _ => { });
        return services.BuildServiceProvider();
    }

    private static async Task<string> IssueJwtAsync(IServiceProvider services)
        => (await services.GetRequiredService<PortalJwtAccessTokenService>().IssueAsync(
            new PortalTokenIssueRequest(
                "field-user", "Field User", null, ["reader"], PortalTokenClientType.Bearer,
                string.Empty, DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None)).Token;

    private static async Task<(AuthenticateResult Result, HttpContext Context)> AuthenticateAsync(
        IServiceProvider services, string token)
    {
        await using var requestScope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = requestScope.ServiceProvider };
        context.Request.Method = "GET";
        context.Request.Path = "/rest/services/parcels/FeatureServer";
        context.Request.Headers.Authorization = "Bearer " + token;
        return (await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme), context);
    }
}
