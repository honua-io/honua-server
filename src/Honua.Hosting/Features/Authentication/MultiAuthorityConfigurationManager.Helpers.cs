// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

internal readonly record struct AuthorityDefinition
{
    public required string Authority { get; init; }
    public IReadOnlyList<string>? IssuerAliases { get; init; }
}

internal readonly record struct AuthoritySource
{
    public required string Authority { get; init; }
    public IReadOnlyList<string>? IssuerAliases { get; init; }
    public required Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync { get; init; }
}

internal sealed partial class MultiAuthorityConfigurationManager
{
    private bool StoreRefreshedConfiguration(AuthorityState state, OpenIdConnectConfiguration configuration)
    {
        if (!IsAllowedDiscoveryIssuer(configuration.Issuer, state.Authority, state.IssuerAliases))
        {
            var issuerMismatch = CreateIssuerMismatch();
            RecordRefreshFailure(state, issuerMismatch);
            lock (state.Gate)
            {
                state.IssuerMismatch = issuerMismatch;
            }

            return false;
        }

        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            state.CachedConfiguration = configuration;
            state.CachedAtUtc = now;
            state.RefreshRequested = false;
            state.NextScheduledRefreshAttemptUtc = null;
            state.IssuerMismatch = null;
        }

        if (_logger is not null)
        {
            var keyCount = configuration.SigningKeys?.Count ?? 0;
            OidcAuthenticationLog.JwksRefreshSucceededForUnknownKid(_logger, state.Authority, keyCount);
        }

        return true;
    }

    private static InvalidOperationException CreateIssuerMismatch()
        => new("OIDC discovery document issuer does not match the configured authority or its aliases.");

    private void RecordRefreshFailure(AuthorityState state, Exception ex)
    {
        var retryAt = _timeProvider.GetUtcNow() + _unknownKidRefreshCooldown;
        lock (state.Gate)
        {
            state.NextScheduledRefreshAttemptUtc = retryAt;
            state.IssuerMismatch = null;
        }

        if (_logger is not null)
        {
            OidcAuthenticationLog.JwksRefreshFailedForUnknownKid(_logger, state.Authority, ex);
        }
    }

    private static void ClearInFlightRefresh(AuthorityState state)
    {
        lock (state.Gate)
        {
            state.InFlightRefresh = null;
        }
    }

    private OpenIdConnectConfiguration RebuildMergedFromCache()
    {
        var collected = new List<(AuthorityState State, OpenIdConnectConfiguration Configuration)>(_authorities.Length);
        foreach (var state in _authorities)
        {
            lock (state.Gate)
            {
                if (state.CachedConfiguration is not null)
                {
                    collected.Add((state, state.CachedConfiguration));
                }
            }
        }

        return PublishMerged(collected);
    }

    private OpenIdConnectConfiguration PublishMerged(
        IReadOnlyList<(AuthorityState State, OpenIdConnectConfiguration Configuration)> sources)
    {
        var accumulator = new PublishAccumulator(BuildInitialAuthorityIndex(_authorities));

        foreach (var (state, configuration) in sources)
        {
            BindAuthorityKeysAndIndex(state, configuration, accumulator);
        }

        _keysByIssuer = accumulator.KeysByIssuer.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<SecurityKey>)pair.Value.ToArray(),
            StringComparer.OrdinalIgnoreCase);
        _authorityByIssuer = accumulator.AuthorityIndex;
        _discoveredIssuers = accumulator.DiscoveredIssuers;
        _mergedConfiguration = accumulator.Merged;
        return accumulator.Merged;
    }

    private static bool IsConfiguredIssuer(string? issuer, TokenValidationParameters validation)
        => !string.IsNullOrWhiteSpace(issuer)
            && (string.Equals(issuer, validation.ValidIssuer, StringComparison.Ordinal)
                || validation.ValidIssuers?.Contains(issuer, StringComparer.Ordinal) == true);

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

    private TimeSpan? GetRemainingCooldown(DateTimeOffset? lastRefreshUtc, DateTimeOffset now)
    {
        if (lastRefreshUtc is not { } previous || _unknownKidRefreshCooldown <= TimeSpan.Zero)
        {
            return null;
        }

        var elapsed = now - previous;
        return elapsed < _unknownKidRefreshCooldown
            ? _unknownKidRefreshCooldown - elapsed
            : null;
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

    private sealed class PublishAccumulator(Dictionary<string, AuthorityState> authorityIndex)
    {
        public OpenIdConnectConfiguration Merged { get; } = new();
        public Dictionary<string, List<SecurityKey>> KeysByIssuer { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AuthorityState> AuthorityIndex { get; } = authorityIndex;
        public HashSet<string> DiscoveredIssuers { get; } = new(StringComparer.Ordinal);
    }

    private static void BindAuthorityKeysAndIndex(
        AuthorityState state,
        OpenIdConnectConfiguration configuration,
        PublishAccumulator accumulator)
    {
        // RFC 8414 §3.3 / OIDC Discovery §4.3: a discovery document's issuer must match the
        // configured authority or one of its explicitly configured issuer aliases. Rejecting
        // mismatches prevents a secondary or compromised IdP from poisoning another issuer's keys.
        if (!IsAllowedDiscoveryIssuer(configuration.Issuer, state.Authority, state.IssuerAliases))
        {
            return;
        }

        accumulator.Merged.Issuer ??= configuration.Issuer;
        accumulator.DiscoveredIssuers.Add(configuration.Issuer);
        var signingKeys = configuration.SigningKeys?.ToList() ?? [];
        foreach (var key in signingKeys)
        {
            accumulator.Merged.SigningKeys.Add(key);
        }

        // Bind strictly to this authority's discovery issuer, authority URL, and explicitly
        // configured issuer aliases (such as Azure AD v1 sts.windows.net) without cross-provider union.
        AddIssuerKeys(accumulator.KeysByIssuer, configuration.Issuer, signingKeys);
        AddIssuerKeys(accumulator.KeysByIssuer, state.Authority, signingKeys);
        IndexAuthority(accumulator.AuthorityIndex, configuration.Issuer, state);
        IndexAuthority(accumulator.AuthorityIndex, state.Authority, state);

        foreach (var alias in state.IssuerAliases)
        {
            AddIssuerKeys(accumulator.KeysByIssuer, alias, signingKeys);
            IndexAuthority(accumulator.AuthorityIndex, alias, state);
        }
    }

    private static bool IsAllowedDiscoveryIssuer(
        string? discoveryIssuer,
        string authority,
        IReadOnlyList<string>? issuerAliases = null)
    {
        if (string.IsNullOrWhiteSpace(discoveryIssuer) || string.IsNullOrWhiteSpace(authority))
        {
            return false;
        }

        var normalizedDiscovery = discoveryIssuer.Trim().TrimEnd('/');
        if (string.Equals(normalizedDiscovery, authority.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (issuerAliases is not null)
        {
            foreach (var alias in issuerAliases)
            {
                if (!string.IsNullOrWhiteSpace(alias)
                    && string.Equals(normalizedDiscovery, alias.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void AddIssuerKeys(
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
            foreach (var alias in state.IssuerAliases)
            {
                IndexAuthority(index, alias, state);
            }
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

    private static AuthorityDefinition[] ToDefinitions(IReadOnlyCollection<string> authorities)
    {
        ArgumentNullException.ThrowIfNull(authorities);
        return authorities
            .Where(static authority => !string.IsNullOrWhiteSpace(authority))
            .Select(static authority => new AuthorityDefinition { Authority = authority })
            .ToArray();
    }

    private static AuthoritySource[] WrapSources(
        IReadOnlyList<(string Authority, Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync)> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources
            .Select(static entry => new AuthoritySource
            {
                Authority = entry.Authority,
                FetchAsync = entry.FetchAsync,
            })
            .ToArray();
    }

    private static AuthoritySource[] CreateHttpSources(
        IReadOnlyCollection<AuthorityDefinition> authorities,
        DiscoveryEndpointPolicy policy,
        HttpClient? backchannelHttpClient = null)
    {
        ArgumentNullException.ThrowIfNull(authorities);
        var requireHttps = (policy & DiscoveryEndpointPolicy.AllowHttp) == 0;
        var httpClient = backchannelHttpClient
            ?? ((policy & DiscoveryEndpointPolicy.AllowPrivateNetworks) != 0
                ? OidcBackchannelHttpHandler.GetSharedClientAllowingPrivateNetworks()
                : OidcBackchannelHttpHandler.GetSharedPublicOnlyClient());
        var retriever = new BoundedHttpDocumentRetriever(httpClient) { RequireHttps = requireHttps };

        return authorities
            .Where(static definition => !string.IsNullOrWhiteSpace(definition.Authority))
            .Select(definition =>
            {
                var normalized = definition.Authority.Trim().TrimEnd('/');
                var metadataAddress = normalized + "/.well-known/openid-configuration";
                return new AuthoritySource
                {
                    Authority = normalized,
                    IssuerAliases = definition.IssuerAliases,
                    FetchAsync = cancel => OpenIdConnectConfigurationRetriever.GetAsync(metadataAddress, retriever, cancel),
                };
            })
            .ToArray();
    }

    internal sealed class BoundedHttpDocumentRetriever(HttpClient httpClient) : IDocumentRetriever
    {
        public bool RequireHttps { get; init; } = true;

        public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(address);
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            {
                throw new ArgumentException($"The address '{address}' is not a valid absolute URI.", nameof(address));
            }

            var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            if (!isHttps && (RequireHttps || !isHttp))
            {
                throw new ArgumentException($"The address '{address}' must use HTTPS.", nameof(address));
            }

            using var response = await httpClient
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var body = await OidcBackchannelHttpHandler
                .ReadBoundedBytesAsync(response.Content, OidcBackchannelHttpHandler.MaxMetadataDocumentBytes, cancel)
                .ConfigureAwait(false);
            return Encoding.UTF8.GetString(body);
        }
    }

    private static AuthoritySource[] CreateSeededSources(
        IReadOnlyList<(string Authority, OpenIdConnectConfiguration Configuration)> seeded)
    {
        ArgumentNullException.ThrowIfNull(seeded);
        return seeded
            .Select(static entry => new AuthoritySource
            {
                Authority = entry.Authority,
                FetchAsync = _ => Task.FromResult(entry.Configuration),
            })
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

    private sealed class AuthorityState(
        string authority,
        IReadOnlyList<string> issuerAliases,
        Func<CancellationToken, Task<OpenIdConnectConfiguration>> fetchAsync)
    {
        public string Authority { get; } = authority;
        public IReadOnlyList<string> IssuerAliases { get; } = issuerAliases;
        public Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync { get; } = fetchAsync;
        public Lock Gate { get; } = new();
        public OpenIdConnectConfiguration? CachedConfiguration { get; set; }
        public bool HasCachedConfiguration
        {
            get
            {
                lock (Gate)
                {
                    return CachedConfiguration is not null;
                }
            }
        }

        public DateTimeOffset? CachedAtUtc { get; set; }
        public DateTimeOffset? LastOnDemandRefreshUtc { get; set; }
        public DateTimeOffset? NextScheduledRefreshAttemptUtc { get; set; }
        public InvalidOperationException? IssuerMismatch { get; set; }
        public bool RefreshRequested { get; set; }
        public Task<OpenIdConnectConfiguration?>? InFlightRefresh { get; set; }
        public Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)>? InFlightColdLoad { get; set; }
    }
}
