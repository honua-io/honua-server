// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
public sealed class DiscoveryUnavailableBearerTests : IDisposable
{
    private const string Authority = "https://identity.example.test";
    private const string OtherIssuer = "https://other-issuer.example.test";
    private const string Audience = "honua";

    private readonly RSA _rsa = RSA.Create(2048);
    private int _fetches;

    public void Dispose() => _rsa.Dispose();

    [UnitTheory]
    [InlineData(OtherIssuer)]
    [InlineData(Authority)]
    public async Task AuthenticateAsync_DiscoveryIssuerMismatch_RefusesTheTokenWithoutThrowing(string tokenIssuer)
    {
        var result = await AuthenticateAsync(tokenIssuer, () => Task.FromResult(OidcSigningTestSupport.Discovery(OtherIssuer, Key)));

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().BeOfType<OidcDiscoveryUnavailableException>();
    }

    [UnitTest]
    public async Task AuthenticateAsync_ProviderUnreachable_RefusesTheTokenWithoutThrowing()
    {
        var result = await AuthenticateAsync(
            Authority,
            static () => Task.FromException<OpenIdConnectConfiguration>(new HttpRequestException("unreachable")));

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().BeOfType<OidcDiscoveryUnavailableException>()
            .Which.InnerException.Should().BeOfType<HttpRequestException>();
    }

    [UnitTest]
    public async Task AuthenticateAsync_DiscoveryIssuerMatches_AcceptsTheToken()
    {
        var result = await AuthenticateAsync(Authority, () => Task.FromResult(OidcSigningTestSupport.Discovery(Authority, Key)));

        result.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public async Task GetConfigurationAsync_DiscoveryIssuerMismatch_IsNotFetchedAgainBeforeTheRetryTime()
    {
        var manager = CreateManager(() => Task.FromResult(OidcSigningTestSupport.Discovery(OtherIssuer, Key)));
        var load = () => manager.GetConfigurationAsync(CancellationToken.None);

        await load.Should().ThrowAsync<InvalidOperationException>();
        await load.Should().ThrowAsync<InvalidOperationException>();

        _fetches.Should().Be(1);
    }

    [UnitTest]
    public async Task GetConfigurationAsync_UnreachableProviderReturns_IsServedOnTheNextRequest()
    {
        var reachable = false;
        var manager = CreateManager(() => reachable
            ? Task.FromResult(OidcSigningTestSupport.Discovery(Authority, Key))
            : Task.FromException<OpenIdConnectConfiguration>(new HttpRequestException("unreachable")));
        var load = () => manager.GetConfigurationAsync(CancellationToken.None);
        await load.Should().ThrowAsync<InvalidOperationException>();

        reachable = true;

        (await load()).Issuer.Should().Be(Authority);
    }

    private RsaSecurityKey Key => new(_rsa) { KeyId = "signing-key" };

    private MultiAuthorityConfigurationManager CreateManager(Func<Task<OpenIdConnectConfiguration>> discover)
        => new([(Authority, _ =>
        {
            _fetches++;
            return discover();
        })]);

    private async Task<AuthenticateResult> AuthenticateAsync(string tokenIssuer, Func<Task<OpenIdConnectConfiguration>> discover)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = Authority,
            ["Oidc:Generic:ClientId"] = Audience,
            ["Oidc:TokenValidation:ValidAudiences:0"] = Audience,
            ["Oidc:TokenValidation:EnableTokenReplayProtection"] = "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOidcAuthentication(configuration);
        services.PostConfigure<JwtBearerOptions>(
            OidcAuthenticationExtensions.JwtBearerScheme,
            options => OidcAuthenticationExtensions.AttachJwksAutoRefresh(options, CreateManager(discover)));
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Authorization =
            $"Bearer {OidcSigningTestSupport.SignToken(tokenIssuer, Audience, Key)}";

        return await context.AuthenticateAsync(OidcAuthenticationExtensions.JwtBearerScheme);
    }
}
