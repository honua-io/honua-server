// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

internal sealed partial class MultiAuthorityConfigurationManager
{
    private IReadOnlyList<SecurityKey> LookupIssuerKeys(string? issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer))
        {
            return [];
        }

        var map = _keysByIssuer;
        var trimmed = issuer.Trim();
        if (map.TryGetValue(trimmed, out var matched))
        {
            return matched;
        }

        return map.TryGetValue(trimmed.TrimEnd('/'), out matched) ? matched : [];
    }

    private AuthorityState? LookupAuthority(string issuer)
    {
        var map = _authorityByIssuer;
        var trimmed = issuer.Trim();
        if (map.TryGetValue(trimmed, out var matched))
        {
            return matched;
        }

        return map.TryGetValue(trimmed.TrimEnd('/'), out matched) ? matched : null;
    }

    private bool IsWithinCooldown(DateTimeOffset? lastRefreshUtc, DateTimeOffset now, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (lastRefreshUtc is not { } previous || _unknownKidRefreshCooldown <= TimeSpan.Zero)
        {
            return false;
        }

        var elapsed = now - previous;
        if (elapsed >= _unknownKidRefreshCooldown)
        {
            return false;
        }

        retryAfter = _unknownKidRefreshCooldown - elapsed;
        return true;
    }

    private void LogRefreshThrottled(string issuer, TimeSpan retryAfter)
    {
        if (_logger is not null)
        {
            OidcAuthenticationLog.JwksRefreshThrottledForUnknownKid(
                _logger,
                issuer,
                Math.Max(0, retryAfter.TotalSeconds));
        }
    }

    internal static void AddIssuerKeys(
        Dictionary<string, List<SecurityKey>> keysByIssuer,
        string? issuer,
        List<SecurityKey> signingKeys)
    {
        if (string.IsNullOrWhiteSpace(issuer))
        {
            return;
        }

        foreach (var candidate in IssuerVariants(issuer))
        {
            if (!keysByIssuer.TryGetValue(candidate, out var list))
            {
                list = [];
                keysByIssuer[candidate] = list;
            }

            foreach (var key in signingKeys.Where(key => !list.Contains(key)))
            {
                list.Add(key);
            }
        }
    }

    private static Dictionary<string, AuthorityState> BuildInitialAuthorityIndex(AuthorityState[] authorities)
    {
        var index = new Dictionary<string, AuthorityState>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in authorities)
        {
            IndexAuthority(index, state.Authority, state);
        }

        return index;
    }

    private static void IndexAuthority(
        Dictionary<string, AuthorityState> index,
        string? issuer,
        AuthorityState state)
    {
        if (string.IsNullOrWhiteSpace(issuer))
        {
            return;
        }

        foreach (var candidate in IssuerVariants(issuer))
        {
            index[candidate] = state;
        }
    }

    private static IEnumerable<string> IssuerVariants(string issuer)
    {
        var trimmed = issuer.Trim();
        if (trimmed.Length == 0)
        {
            yield break;
        }

        yield return trimmed;
        var withoutSlash = trimmed.TrimEnd('/');
        if (withoutSlash.Length > 0 && !string.Equals(withoutSlash, trimmed, StringComparison.Ordinal))
        {
            yield return withoutSlash;
        }
    }

    private static (string Authority, Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync)[] CreateHttpSources(
        IReadOnlyCollection<string> authorities,
        DiscoveryEndpointPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(authorities);
        var requireHttps = (policy & DiscoveryEndpointPolicy.AllowHttp) == 0;
        var httpClient = (policy & DiscoveryEndpointPolicy.AllowPrivateNetworks) != 0
            ? OidcBackchannelHttpHandler.GetSharedClientAllowingPrivateNetworks()
            : OidcBackchannelHttpHandler.GetSharedPublicOnlyClient();
        var retriever = new HttpDocumentRetriever(httpClient) { RequireHttps = requireHttps };

        return authorities
            .Where(static authority => !string.IsNullOrWhiteSpace(authority))
            .Select(authority =>
            {
                var normalized = authority.Trim().TrimEnd('/');
                var metadataAddress = normalized + "/.well-known/openid-configuration";
                return (
                    Authority: normalized,
                    FetchAsync: (Func<CancellationToken, Task<OpenIdConnectConfiguration>>)(
                        cancel => OpenIdConnectConfigurationRetriever.GetAsync(metadataAddress, retriever, cancel)));
            })
            .ToArray();
    }

    private static (string Authority, Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync)[] CreateSeededSources(
        IReadOnlyList<(string Authority, OpenIdConnectConfiguration Configuration)> seeded)
    {
        ArgumentNullException.ThrowIfNull(seeded);
        return seeded
            .Select(static entry => (
                entry.Authority,
                FetchAsync: (Func<CancellationToken, Task<OpenIdConnectConfiguration>>)(
                    _ => Task.FromResult(entry.Configuration))))
            .ToArray();
    }

    internal static string SanitizeLogValue(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, MaxLoggedKeyIdLength));
        foreach (var ch in value.Trim())
        {
            if (builder.Length >= MaxLoggedKeyIdLength)
            {
                break;
            }

            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.Length > 0 ? builder.ToString() : "<empty>";
    }
}
