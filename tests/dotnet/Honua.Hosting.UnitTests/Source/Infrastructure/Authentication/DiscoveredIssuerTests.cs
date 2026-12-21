// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
public sealed class DiscoveredIssuerTests : IDisposable
{
    private const string GenericAuthority = "https://generic.example";
    private const string GenericClient = "generic-client";
    private const string OktaAuthority = "https://workforce.okta.com";
    private const string OktaClient = "okta-client";

    private readonly RSA _genericRsa = RSA.Create(2048);
    private readonly RSA _oktaRsa = RSA.Create(2048);

    public void Dispose()
    {
        _genericRsa.Dispose();
        _oktaRsa.Dispose();
    }

    [UnitTheory]
    [InlineData(GenericAuthority + "/", GenericClient)]
    [InlineData(GenericAuthority, GenericClient)]
    public async Task ValidateToken_LaterProviderAdvertisesTrailingSlash_AcceptsItsIssuerAndAudience(
        string issuer, string audience)
    {
        (await ValidateGenericSignedTokenAsync(issuer, audience)).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(GenericAuthority + "/", OktaClient)]
    [InlineData(GenericAuthority + "//", GenericClient)]
    [InlineData("https://other.example/", GenericClient)]
    public async Task ValidateToken_LaterProviderAdvertisesTrailingSlash_RejectsAnyOtherIssuerOrAudience(
        string issuer, string audience)
    {
        (await ValidateGenericSignedTokenAsync(issuer, audience)).Should().BeFalse();
    }

    [UnitTest]
    public void AudienceValidator_IssuerWithTrailingSlash_UsesThatProvidersAudiences()
    {
        var parameters = CreateParameters();
        var token = new JsonWebToken(
            OidcSigningTestSupport.SignToken(GenericAuthority + "/", OktaClient, Key(_genericRsa, "generic")));

        parameters.AudienceValidator([OktaClient], token, parameters).Should().BeFalse();
        parameters.AudienceValidator([GenericClient], token, parameters).Should().BeTrue();
    }

    private async Task<bool> ValidateGenericSignedTokenAsync(string issuer, string audience)
    {
        var (handler, parameters) = await CreateBearerValidationAsync();
        var token = OidcSigningTestSupport.SignToken(issuer, audience, Key(_genericRsa, "generic"));
        return (await handler.ValidateTokenAsync(token, parameters)).IsValid;
    }

    private async Task<(JwksAutoRefreshTokenHandler Handler, TokenValidationParameters Parameters)> CreateBearerValidationAsync()
    {
        var manager = new MultiAuthorityConfigurationManager(
        [
            (OktaAuthority, OidcSigningTestSupport.Discovery(OktaAuthority, Key(_oktaRsa, "okta"))),
            (GenericAuthority, OidcSigningTestSupport.Discovery(GenericAuthority + "/", Key(_genericRsa, "generic"))),
        ]);
        await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = CreateParameters();
        manager.BindIssuerSigningKeys(parameters);
        manager.BindDiscoveredIssuers(parameters);
        return (new JwksAutoRefreshTokenHandler(manager), parameters);
    }

    private static TokenValidationParameters CreateParameters()
    {
        var runtimeProviders = Substitute.For<IOidcRuntimeProviderSource>();
        runtimeProviders.Current.Returns([]);
        return OidcTokenValidationParametersFactory.Build(CreateOptions(), runtimeProviders).Parameters;
    }

    private static OidcAuthenticationOptions CreateOptions() => new()
    {
        Enabled = true,
        Okta = new OktaProviderOptions
        {
            Enabled = true,
            OrgUrl = "workforce.okta.com",
            ClientId = OktaClient,
            ClientSecret = "secret",
        },
        Generic = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = GenericAuthority,
            ClientId = GenericClient,
        },
    };

    private static RsaSecurityKey Key(RSA rsa, string keyId) => new(rsa) { KeyId = keyId };
}
