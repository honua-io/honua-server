// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class OidcTokenAudienceTests
{
    // An explicit empty source keeps these tests off the process-wide runtime source that any test host attaches.
    private static readonly IOidcRuntimeProviderSource NoRuntimeProviders = new EmptyRuntimeProviderSource();

    [UnitTheory]
    [InlineData(true, "https://issuer.example", "configured-client", "access", null, true)]
    [InlineData(false, "https://issuer.example", "configured-client", "access", null, false)]
    [InlineData(true, "https://other.example", "configured-client", "access", null, false)]
    [InlineData(true, "https://issuer.example", "other-client", "access", null, false)]
    [InlineData(true, "https://issuer.example", null, "access", null, false)]
    [InlineData(true, "https://issuer.example", "configured-client", "id", null, false)]
    [InlineData(true, "https://issuer.example", "configured-client", null, null, false)]
    [InlineData(true, "https://issuer.example", "configured-client", "access", "wrong-audience", false)]
    [InlineData(false, "https://issuer.example", null, "id", "configured-client", true)]
    public void ClientIdFallback_IsOptInAndBoundToAccessTokenIssuerAndClient(
        bool enabled, string issuer, string? clientId, string? tokenUse, string? audience, bool expected)
    {
        var options = CreateOptions(enabled);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;
        var claims = new List<Claim>();
        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }
        if (tokenUse is not null)
        {
            claims.Add(new Claim("token_use", tokenUse));
        }
        var token = new JwtSecurityToken(issuer: issuer, audience: audience, claims: claims);
        var encoded = new JwtSecurityTokenHandler().WriteToken(token);
        SecurityToken[] tokens = [token, new JsonWebToken(encoded)];

        foreach (var parsed in tokens)
        {
            Assert.Equal(expected, parameters.AudienceValidator!(token.Audiences, parsed, parameters));
        }
    }

    [UnitTheory]
    [InlineData("client_id", "configured-client")]
    [InlineData("token_use", "access")]
    [InlineData("aud", "")]
    public void ClientIdFallback_RejectsDuplicateBindingClaimsAndPresentAudience(string claimType, string value)
    {
        var parameters = OidcTokenValidationParametersFactory.Build(CreateOptions(true), NoRuntimeProviders).Parameters;
        var token = new JwtSecurityToken(issuer: "https://issuer.example", claims:
        [
            new Claim("client_id", "configured-client"),
            new Claim("token_use", "access"),
            new Claim(claimType, value)
        ]);
        var encoded = new JwtSecurityTokenHandler().WriteToken(token);
        SecurityToken[] tokens = [token, new JsonWebToken(encoded)];

        foreach (var parsed in tokens)
        {
            Assert.False(parameters.AudienceValidator!(token.Audiences, parsed, parameters));
        }
    }

    [UnitTheory]
    [InlineData("[]")]
    [InlineData("null")]
    public void ClientIdFallback_RejectsEmptyAudiencePayload(string audienceJson)
    {
        var parameters = OidcTokenValidationParametersFactory.Build(CreateOptions(true), NoRuntimeProviders).Parameters;
        var payload = "{\"iss\":\"https://issuer.example\",\"client_id\":\"configured-client\",\"token_use\":\"access\",\"aud\":" + audienceJson + "}";
        var encoded = Base64UrlEncoder.Encode("{\"alg\":\"none\"}") + "." + Base64UrlEncoder.Encode(payload) + ".";
        SecurityToken[] tokens = [new JwtSecurityToken(encoded), new JsonWebToken(encoded)];

        foreach (var token in tokens)
        {
            Assert.False(parameters.AudienceValidator!([], token, parameters));
        }
    }

    [UnitTest]
    public void ClientIdFallback_DoesNotRelaxBrokerIdTokenAudience()
    {
        var options = CreateOptions(true);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;
        var provider = Assert.Single(OidcProviderCatalog.GetProviders(options, NoRuntimeProviders));
        var narrowed = OidcTokenValidationParametersFactory.NarrowToProvider(parameters, provider, options);
        var token = new JwtSecurityToken(issuer: "https://issuer.example",
            claims: [new Claim("client_id", "configured-client"), new Claim("token_use", "access")]);

        Assert.False(narrowed.AudienceValidator!(token.Audiences, token, narrowed));
    }

    [UnitTest]
    public void Build_MultipleProviders_DoesNotShareConfiguredAgentAudienceAcrossIssuers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Generic:Enabled"] = "true",
            ["Generic:Authority"] = "https://issuer-a.example",
            ["Generic:ClientId"] = "client-a",
            ["Okta:Enabled"] = "true",
            ["Okta:OrgUrl"] = "example.okta.test",
            ["Okta:ClientId"] = "client-b",
            ["AgentAudiences:0"] = "shared-agent-aud"
        }).Build();
        var options = new OidcAuthenticationOptions();
        configuration.Bind(options);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;

        var tokenA = new JwtSecurityToken(issuer: "https://issuer-a.example", audience: "shared-agent-aud");
        var tokenB = new JwtSecurityToken(issuer: "https://example.okta.test/oauth2/default", audience: "shared-agent-aud");

        Assert.False(parameters.AudienceValidator!(tokenA.Audiences, tokenA, parameters));
        Assert.False(parameters.AudienceValidator!(tokenB.Audiences, tokenB, parameters));
        Assert.DoesNotContain("shared-agent-aud", parameters.ValidAudiences);
    }

    [UnitTest]
    public void Build_SingleProvider_AcceptsConfiguredAgentAudienceOnlyForThatProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Generic:Enabled"] = "true",
            ["Generic:Authority"] = "https://issuer-a.example",
            ["Generic:ClientId"] = "client-a",
            ["AgentAudiences:0"] = "provider-a-agent-aud",
            ["TokenValidation:ValidIssuers:0"] = "https://extra.example",
            ["TokenValidation:ValidAudiences:0"] = "extra-aud"
        }).Build();
        var options = new OidcAuthenticationOptions();
        configuration.Bind(options);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;

        var providerToken = new JwtSecurityToken(issuer: "https://issuer-a.example", audience: "provider-a-agent-aud");
        var extraIssuerAgentToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "provider-a-agent-aud");
        var extraIssuerExplicitToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "extra-aud");

        Assert.True(parameters.AudienceValidator!(providerToken.Audiences, providerToken, parameters));
        Assert.False(parameters.AudienceValidator!(extraIssuerAgentToken.Audiences, extraIssuerAgentToken, parameters));
        Assert.True(parameters.AudienceValidator!(extraIssuerExplicitToken.Audiences, extraIssuerExplicitToken, parameters));
    }

    [UnitTest]
    public void Build_OneProviderBesideAnUnreadableOne_RefusesTheAgentAudience()
    {
        var options = CreateOptions(false);
        options.AgentAudiences = ["agent-aud"];

        var alone = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;
        var degraded = OidcTokenValidationParametersFactory.Build(options, new UnreadableSavedProvider()).Parameters;

        var token = new JwtSecurityToken(issuer: "https://issuer.example", audience: "agent-aud");
        Assert.True(alone.AudienceValidator!(token.Audiences, token, alone));
        Assert.False(degraded.AudienceValidator!(token.Audiences, token, degraded));
    }

    [UnitTest]
    public void Build_TwoClientsOfOneAuthority_AcceptsConfiguredAgentAudience()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Generic:Enabled"] = "true",
            ["Generic:Authority"] = "https://example.okta.test/oauth2/default/",
            ["Generic:ClientId"] = "client-a",
            ["Okta:Enabled"] = "true",
            ["Okta:OrgUrl"] = "example.okta.test",
            ["Okta:ClientId"] = "client-b",
            ["AgentAudiences:0"] = "agent-aud"
        }).Build();
        var options = new OidcAuthenticationOptions();
        configuration.Bind(options);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;
        var token = new JwtSecurityToken(issuer: "https://example.okta.test/oauth2/default", audience: "agent-aud");

        Assert.True(parameters.AudienceValidator!(token.Audiences, token, parameters));
    }

    [UnitTest]
    public void Build_UnpairedIssuer_DoesNotAcceptProviderSpecificAudiences()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Generic:Enabled"] = "true",
            ["Generic:Authority"] = "https://issuer-a.example",
            ["Generic:ClientId"] = "client-a",
            ["Auth0:Enabled"] = "true",
            ["Auth0:Domain"] = "example.auth0.test",
            ["Auth0:ClientId"] = "auth0-client",
            ["Auth0:Audience"] = "https://api.auth0.test",
            ["TokenValidation:ValidIssuers:0"] = "https://extra.example",
            ["TokenValidation:ValidAudiences:0"] = "extra-aud"
        }).Build();
        var options = new OidcAuthenticationOptions();
        configuration.Bind(options);
        var parameters = OidcTokenValidationParametersFactory.Build(options, NoRuntimeProviders).Parameters;

        var genericClientToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "client-a");
        var auth0AudienceToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "https://api.auth0.test");
        var auth0ClientToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "auth0-client");
        var explicitAudienceToken = new JwtSecurityToken(issuer: "https://extra.example", audience: "extra-aud");

        Assert.False(parameters.AudienceValidator!(genericClientToken.Audiences, genericClientToken, parameters));
        Assert.False(parameters.AudienceValidator!(auth0AudienceToken.Audiences, auth0AudienceToken, parameters));
        Assert.False(parameters.AudienceValidator!(auth0ClientToken.Audiences, auth0ClientToken, parameters));
        Assert.True(parameters.AudienceValidator!(explicitAudienceToken.Audiences, explicitAudienceToken, parameters));
    }

    private static OidcAuthenticationOptions CreateOptions(bool enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Generic:Enabled"] = "true",
            ["Generic:Authority"] = "https://issuer.example",
            ["Generic:ClientId"] = "configured-client",
            ["Generic:AcceptClientIdAsAudience"] = enabled.ToString()
        }).Build();
        var options = new OidcAuthenticationOptions();
        configuration.Bind(options);
        return options;
    }

    private sealed class UnreadableSavedProvider : IOidcRuntimeProviderSource
    {
        public IReadOnlyList<OidcRuntimeProvider> Current { get; } = [OidcRuntimeProvider.Unreadable("lost-provider")];
    }

    private sealed class EmptyRuntimeProviderSource : IOidcRuntimeProviderSource
    {
        public IReadOnlyList<OidcRuntimeProvider> Current { get; } = [];
    }
}
