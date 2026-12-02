// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

// Signature validation uses only the keys for the token issuer; a merged key union would let one provider sign a token that names another issuer.
internal sealed partial class MultiAuthorityConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>
{
    internal static readonly TimeSpan DefaultUnknownKidRefreshCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultAutomaticRefreshInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultRefreshTimeout = TimeSpan.FromSeconds(10);
    private const int MaxLoggedKeyIdLength = 64;

    private readonly AuthorityState[] _authorities;
    private readonly TimeSpan _unknownKidRefreshCooldown;
    private readonly TimeSpan _automaticRefreshInterval;
    private readonly TimeSpan _refreshTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private volatile OpenIdConnectConfiguration? _mergedConfiguration;
    private volatile IReadOnlyDictionary<string, IReadOnlyList<SecurityKey>> _keysByIssuer =
        new Dictionary<string, IReadOnlyList<SecurityKey>>(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyDictionary<string, AuthorityState> _authorityByIssuer;

    internal MultiAuthorityConfigurationManager(
        IReadOnlyCollection<string> authorities,
        DiscoveryEndpointPolicy policy,
        JwksRefreshOptions? refreshOptions = null)
        : this(CreateHttpSources(authorities, policy), refreshOptions)
    {
    }

    internal MultiAuthorityConfigurationManager(
        IReadOnlyList<(string Authority, OpenIdConnectConfiguration Configuration)> seeded,
        JwksRefreshOptions? refreshOptions = null)
        : this(CreateSeededSources(seeded), refreshOptions)
    {
    }

    internal MultiAuthorityConfigurationManager(
        IReadOnlyList<(string Authority, Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync)> sources,
        JwksRefreshOptions? refreshOptions = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var options = refreshOptions ?? new JwksRefreshOptions
        {
            UnknownKidRefreshCooldown = DefaultUnknownKidRefreshCooldown,
        };
        _unknownKidRefreshCooldown = options.UnknownKidRefreshCooldown < TimeSpan.Zero
            ? DefaultUnknownKidRefreshCooldown
            : options.UnknownKidRefreshCooldown;
        _automaticRefreshInterval = options.AutomaticRefreshInterval is { Ticks: > 0 } interval
            ? interval
            : DefaultAutomaticRefreshInterval;
        _refreshTimeout = options.RefreshTimeout is { Ticks: > 0 } timeout
            ? timeout
            : DefaultRefreshTimeout;
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _logger = options.Logger;
        _authorities = sources
            .Where(static source => !string.IsNullOrWhiteSpace(source.Authority))
            .Select(static source => new AuthorityState(source.Authority.Trim().TrimEnd('/'), source.FetchAsync))
            .ToArray();
        _authorityByIssuer = BuildInitialAuthorityIndex(_authorities);
    }

    public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
        var collected = new List<(AuthorityState State, OpenIdConnectConfiguration Configuration)>(_authorities.Length);
        Exception? firstFailure = null;

        foreach (var state in _authorities)
        {
            var (configuration, failure) = await GetOrFetchAuthorityAsync(state, cancel).ConfigureAwait(false);
            if (configuration is not null)
            {
                collected.Add((state, configuration));
                continue;
            }

            firstFailure ??= failure;
        }

        if (collected.Count == 0)
        {
            throw firstFailure
                ?? new InvalidOperationException("No OIDC authorities are configured for metadata discovery.");
        }

        return PublishMerged(collected);
    }

    internal void BindIssuerSigningKeys(TokenValidationParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.TryAllIssuerSigningKeys = false;
        parameters.IssuerSigningKeyResolver = (_, securityToken, kid, _) =>
            ResolveSigningKeys(securityToken?.Issuer, kid);
    }

    // An unknown issuer returns an empty key set, never null, because a null resolver result would fall back to the merged key union.
    internal IEnumerable<SecurityKey> ResolveSigningKeys(string? issuer, string? kid = null)
    {
        var keys = LookupIssuerKeys(issuer);
        if (keys.Count == 0 || string.IsNullOrWhiteSpace(kid))
        {
            return keys;
        }

        var matched = keys.Where(key => string.Equals(key.KeyId, kid, StringComparison.Ordinal)).ToArray();
        if (matched.Length > 0)
        {
            return matched;
        }

        return keys.Where(static key => string.IsNullOrEmpty(key.KeyId)).ToArray();
    }

    internal bool HasUnknownKid(string? issuer, string? kid)
    {
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(kid))
        {
            return false;
        }

        if (LookupAuthority(issuer) is null)
        {
            return false;
        }

        var keys = LookupIssuerKeys(issuer);
        return !keys.Any(key => string.Equals(key.KeyId, kid, StringComparison.Ordinal));
    }

    internal async Task<JwksRefreshResult> TryRefreshForUnknownKidAsync(
        string issuer,
        string kid,
        CancellationToken cancel)
    {
        var state = LookupAuthority(issuer);
        if (state is null)
        {
            return new JwksRefreshResult(JwksRefreshOutcome.UnknownIssuer);
        }

        if (!HasUnknownKid(issuer, kid))
        {
            return new JwksRefreshResult(JwksRefreshOutcome.AlreadyKnown, _mergedConfiguration);
        }

        var safeKid = SanitizeLogValue(kid);
        var (refreshTask, retryAfter) = BeginOrJoinOnDemandRefresh(state, safeKid);
        if (refreshTask is null)
        {
            LogRefreshThrottled(state.Authority, retryAfter);
            return new JwksRefreshResult(JwksRefreshOutcome.Throttled, RetryAfter: retryAfter);
        }

        var refreshed = await refreshTask.WaitAsync(cancel).ConfigureAwait(false);
        return refreshed is not null
            ? new JwksRefreshResult(JwksRefreshOutcome.Refreshed, RebuildMergedFromCache())
            : new JwksRefreshResult(JwksRefreshOutcome.Failed);
    }

    public void RequestRefresh()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var state in _authorities)
        {
            lock (state.Gate)
            {
                if (GetRemainingCooldown(state.LastOnDemandRefreshUtc, now) is not null)
                {
                    continue;
                }

                state.RefreshRequested = true;
            }
        }
    }

    private (Task<OpenIdConnectConfiguration?>? Task, TimeSpan RetryAfter) BeginOrJoinOnDemandRefresh(
        AuthorityState state,
        string safeKid)
    {
        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            if (state.InFlightRefresh is { IsCompleted: false } existing)
            {
                return (existing, TimeSpan.Zero);
            }

            if (GetRemainingCooldown(state.LastOnDemandRefreshUtc, now) is { } retryAfter)
            {
                return (null, retryAfter);
            }

            state.LastOnDemandRefreshUtc = now;
            state.InFlightRefresh = RefreshAuthorityCoreAsync(state, safeKid);
            return (state.InFlightRefresh, TimeSpan.Zero);
        }
    }

    private async Task<OpenIdConnectConfiguration?> RefreshAuthorityCoreAsync(
        AuthorityState state,
        string safeKid)
    {
        if (_logger is not null)
        {
            OidcAuthenticationLog.JwksRefreshTriggeredForUnknownKid(_logger, state.Authority, safeKid);
        }

        using var timeoutCts = new CancellationTokenSource(_refreshTimeout);
        try
        {
            var configuration = await state.FetchAsync(timeoutCts.Token).ConfigureAwait(false);
            StoreRefreshedConfiguration(state, configuration);
            return configuration;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                OidcAuthenticationLog.JwksRefreshFailedForUnknownKid(_logger, state.Authority, ex);
            }

            return null;
        }
        finally
        {
            ClearInFlightRefresh(state);
        }
    }

    private void StoreRefreshedConfiguration(AuthorityState state, OpenIdConnectConfiguration configuration)
    {
        lock (state.Gate)
        {
            state.CachedConfiguration = configuration;
            state.CachedAtUtc = _timeProvider.GetUtcNow();
            state.RefreshRequested = false;
        }

        if (_logger is not null)
        {
            var keyCount = configuration.SigningKeys?.Count ?? 0;
            OidcAuthenticationLog.JwksRefreshSucceededForUnknownKid(_logger, state.Authority, keyCount);
        }
    }

    private static void ClearInFlightRefresh(AuthorityState state)
    {
        lock (state.Gate)
        {
            state.InFlightRefresh = null;
        }
    }

    private async Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> GetOrFetchAuthorityAsync(
        AuthorityState state,
        CancellationToken cancel)
    {
        var cached = TryGetFreshCachedConfiguration(state);
        if (cached is not null)
        {
            return (cached, null);
        }

        try
        {
            var fetched = await state.FetchAsync(cancel).ConfigureAwait(false);
            lock (state.Gate)
            {
                state.CachedConfiguration = fetched;
                state.CachedAtUtc = _timeProvider.GetUtcNow();
                state.RefreshRequested = false;
            }

            return (fetched, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep serving the last known good configuration if one exists; otherwise tolerate
            // an unreachable authority so other configured providers remain operational.
            lock (state.Gate)
            {
                return (state.CachedConfiguration, ex);
            }
        }
    }

    private OpenIdConnectConfiguration? TryGetFreshCachedConfiguration(AuthorityState state)
    {
        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            if (state.CachedConfiguration is null || state.RefreshRequested)
            {
                return null;
            }

            var age = state.CachedAtUtc is { } cachedAt ? now - cachedAt : TimeSpan.MaxValue;
            return age < _automaticRefreshInterval ? state.CachedConfiguration : null;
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
        var merged = new OpenIdConnectConfiguration();
        var keysByIssuer = new Dictionary<string, List<SecurityKey>>(StringComparer.OrdinalIgnoreCase);
        var authorityIndex = BuildInitialAuthorityIndex(_authorities);

        foreach (var (state, configuration) in sources)
        {
            merged.Issuer ??= configuration.Issuer;
            var signingKeys = configuration.SigningKeys?.ToList() ?? [];
            foreach (var key in signingKeys)
            {
                merged.SigningKeys.Add(key);
            }

            // Bind to the discovery issuer and to the configured authority URL. A token's
            // iss usually matches discovery, but some providers emit the authority form.
            AddIssuerKeys(keysByIssuer, configuration.Issuer, signingKeys);
            AddIssuerKeys(keysByIssuer, state.Authority, signingKeys);
            IndexAuthority(authorityIndex, configuration.Issuer, state);
            IndexAuthority(authorityIndex, state.Authority, state);
        }

        _keysByIssuer = keysByIssuer.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<SecurityKey>)pair.Value.ToArray(),
            StringComparer.OrdinalIgnoreCase);
        _authorityByIssuer = authorityIndex;
        _mergedConfiguration = merged;
        return merged;
    }

    private sealed class AuthorityState(
        string authority,
        Func<CancellationToken, Task<OpenIdConnectConfiguration>> fetchAsync)
    {
        public string Authority { get; } = authority;
        public Func<CancellationToken, Task<OpenIdConnectConfiguration>> FetchAsync { get; } = fetchAsync;
        public Lock Gate { get; } = new();
        public OpenIdConnectConfiguration? CachedConfiguration { get; set; }
        public DateTimeOffset? CachedAtUtc { get; set; }
        public DateTimeOffset? LastOnDemandRefreshUtc { get; set; }
        public bool RefreshRequested { get; set; }
        public Task<OpenIdConnectConfiguration?>? InFlightRefresh { get; set; }
    }
}
