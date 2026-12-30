// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace Honua.Infrastructure.Authentication;

// A per-issuer audience check rejects a token whose audience belongs to a different configured provider.
internal static class OidcTokenValidationParametersFactory
{
    public readonly record struct BuildResult(
        TokenValidationParameters Parameters,
        IReadOnlyList<string> Authorities);

    public static BuildResult Build(
        OidcAuthenticationOptions options,
        IOidcRuntimeProviderSource? runtimeProviders = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = options.TokenValidation.ValidateIssuer,
            ValidateAudience = options.TokenValidation.ValidateAudience,
            ValidateLifetime = options.TokenValidation.ValidateLifetime,
            ValidateIssuerSigningKey = options.TokenValidation.ValidateIssuerSigningKey,
            ClockSkew = options.TokenValidation.ClockSkew,
            NameClaimType = options.ClaimsMapping.NameClaimType,
            RoleClaimType = options.ClaimsMapping.RoleClaimType,
        };

        var issuers = new HashSet<string>(StringComparer.Ordinal);
        var audiences = new HashSet<string>(StringComparer.Ordinal);
        var explicitAudiences = new HashSet<string>(StringComparer.Ordinal);
        var audiencesByIssuer = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var authorities = new List<string>();

        var catalog = OidcProviderCatalog.Read(options, runtimeProviders);
        foreach (var provider in catalog.Providers)
        {
            if (!provider.IsValid)
            {
                continue;
            }

            AddProviderBinding(provider, options, issuers, audiences, audiencesByIssuer, authorities);
        }

        foreach (var issuer in options.TokenValidation.ValidIssuers)
        {
            if (!string.IsNullOrWhiteSpace(issuer))
            {
                issuers.Add(issuer);
            }
        }

        foreach (var audience in options.TokenValidation.ValidAudiences)
        {
            if (!string.IsNullOrWhiteSpace(audience))
            {
                var trimmed = audience.Trim();
                audiences.Add(trimmed);
                explicitAudiences.Add(trimmed);
            }
        }

        // An agent audience names no issuer, so it is only unambiguous when every provider shares one authority.
        // The authority of an unreadable provider is not known, so it counts as another one.
        if (authorities.Count + catalog.UnreadableCount <= 1)
        {
            AddAgentAudiences(options.AgentAudiences, audiences, audiencesByIssuer);
        }

        parameters.ValidIssuers = issuers.ToArray();
        parameters.ValidAudiences = audiences.ToArray();
        if (options.TokenValidation.ValidateAudience && audiencesByIssuer.Count > 0)
        {
            parameters.AudienceValidator = CreateAudienceValidator(options, audiencesByIssuer, explicitAudiences);
        }

        var staticSigningKey = options.TokenValidation.SymmetricSigningKey;
        parameters.ValidAlgorithms = OidcAuthenticationExtensions.ResolveAllowedJwtAlgorithms(staticSigningKey);
        if (!string.IsNullOrWhiteSpace(staticSigningKey))
        {
            parameters.IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(staticSigningKey));
        }

        return new BuildResult(parameters, authorities);
    }

    private static AudienceValidator CreateAudienceValidator(
        OidcAuthenticationOptions options,
        Dictionary<string, HashSet<string>> pairing,
        HashSet<string> unpairedAudiences)
        => (tokenAudiences, securityToken, _) =>
        {
            if (AcceptClientIdAudience(options, securityToken))
            {
                return true;
            }

            var issuer = securityToken?.Issuer;
            if (!string.IsNullOrWhiteSpace(issuer) && pairing.TryGetValue(AudiencePairingKey(issuer), out var allowedForIssuer))
            {
                return tokenAudiences is not null && tokenAudiences.Any(allowedForIssuer.Contains);
            }

            return tokenAudiences is not null && tokenAudiences.Any(unpairedAudiences.Contains);
        };

    private static void AddAgentAudiences(
        string[] agentAudiences,
        HashSet<string> audiences,
        Dictionary<string, HashSet<string>> audiencesByIssuer)
    {
        foreach (var agentAudience in agentAudiences)
        {
            if (string.IsNullOrWhiteSpace(agentAudience))
            {
                continue;
            }

            var trimmed = agentAudience.Trim();
            audiences.Add(trimmed);
            foreach (var allowed in audiencesByIssuer.Values)
            {
                allowed.Add(trimmed);
            }
        }
    }

    // This opt-in applies only to access tokens from the configured generic issuer.
    // A present aud must still pass normal audience validation. Broker ID tokens use
    // NarrowToProvider and never take this fallback.
    internal static bool AcceptClientIdAudience(OidcAuthenticationOptions options, SecurityToken? token)
    {
        if (options.Generic is not { IsValid: true, AcceptClientIdAsAudience: true } provider ||
            token?.Issuer is not { } issuer || provider.Authority is not { } authority ||
            !string.Equals(AudiencePairingKey(issuer), AudiencePairingKey(authority), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        IEnumerable<Claim> claims = token switch
        {
            JwtSecurityToken jwt => jwt.Claims,
            JsonWebToken jwt => jwt.Claims,
            _ => []
        };
        var values = claims.ToArray();
        var hasAudience = token switch
        {
            JwtSecurityToken jwt => jwt.Payload.ContainsKey("aud"),
            JsonWebToken jwt => jwt.TryGetPayloadValue<object>("aud", out _),
            _ => true
        };
        if (hasAudience)
        {
            return false;
        }

        var clientIds = values.Where(claim => claim.Type == "client_id").ToArray();
        var tokenUses = values.Where(claim => claim.Type == "token_use").ToArray();
        return clientIds.Length == 1 && tokenUses.Length == 1 &&
            clientIds[0].ValueType == ClaimValueTypes.String &&
            tokenUses[0].ValueType == ClaimValueTypes.String &&
            string.Equals(clientIds[0].Value, provider.ClientId?.Trim(), StringComparison.Ordinal) &&
            string.Equals(tokenUses[0].Value, "access", StringComparison.Ordinal);
    }

    // Parameters are limited to the provider that started the broker flow so a token from another configured authority cannot be substituted.
    public static TokenValidationParameters NarrowToProvider(
        TokenValidationParameters parameters,
        OidcProviderRegistration provider,
        OidcAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options);

        var issuers = new HashSet<string>(StringComparer.Ordinal);
        var audiences = new HashSet<string>(StringComparer.Ordinal);
        var pairing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        AddProviderBinding(provider, options, issuers, audiences, pairing, authorities: []);

        var narrowed = parameters.Clone();
        narrowed.ValidIssuer = null;
        narrowed.ValidIssuers = issuers.ToArray();
        narrowed.ValidAudiences = audiences.ToArray();
        narrowed.AudienceValidator = (tokenAudiences, _, _) =>
            tokenAudiences is not null && tokenAudiences.Any(audience =>
                audiences.Contains(audience));
        return narrowed;
    }

    // Discovery accepts an issuer that spells the authority with or without a trailing slash, and both
    // spellings must select that provider's audiences rather than the union of every provider's.
    private static string AudiencePairingKey(string issuer) => issuer.Trim().TrimEnd('/');

    private static void AddProviderBinding(
        OidcProviderRegistration provider,
        OidcAuthenticationOptions options,
        HashSet<string> issuers,
        HashSet<string> audiences,
        Dictionary<string, HashSet<string>> audiencesByIssuer,
        List<string> authorities)
    {
        if (string.IsNullOrWhiteSpace(provider.Authority) || string.IsNullOrWhiteSpace(provider.ClientId))
        {
            return;
        }

        var authority = provider.Authority.Trim();
        var metadataAuthority = authority.TrimEnd('/');
        if (!authorities.Contains(metadataAuthority, StringComparer.OrdinalIgnoreCase))
        {
            authorities.Add(metadataAuthority);
        }

        var providerIssuers = new List<string> { authority };
        var providerAudiences = new List<string> { provider.ClientId.Trim() };

        if (string.Equals(provider.Type, "AzureAd", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(options.AzureAd?.TenantId))
        {
            providerIssuers.Add($"https://sts.windows.net/{options.AzureAd.TenantId}/");
            providerAudiences.Add($"api://{provider.ClientId.Trim()}");
        }

        if (string.Equals(provider.Type, "Auth0", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(options.Auth0?.Audience))
        {
            providerAudiences.Add(options.Auth0.Audience);
        }

        foreach (var issuer in providerIssuers)
        {
            issuers.Add(issuer);
            var pairingKey = AudiencePairingKey(issuer);
            if (!audiencesByIssuer.TryGetValue(pairingKey, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                audiencesByIssuer[pairingKey] = set;
            }

            foreach (var audience in providerAudiences)
            {
                set.Add(audience);
                audiences.Add(audience);
            }
        }
    }
}
