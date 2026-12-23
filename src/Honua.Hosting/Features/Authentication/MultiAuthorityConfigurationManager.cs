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
    private volatile HashSet<string> _discoveredIssuers = new(StringComparer.Ordinal);

    internal MultiAuthorityConfigurationManager(
        IReadOnlyCollection<string> authorities,
        DiscoveryEndpointPolicy policy,
        JwksRefreshOptions? refreshOptions = null)
        : this(CreateHttpSources(ToDefinitions(authorities), policy, refreshOptions?.BackchannelHttpClient), refreshOptions)
    {
    }

    internal MultiAuthorityConfigurationManager(
        IReadOnlyCollection<AuthorityDefinition> authorities,
        DiscoveryEndpointPolicy policy,
        JwksRefreshOptions? refreshOptions = null)
        : this(CreateHttpSources(authorities, policy, refreshOptions?.BackchannelHttpClient), refreshOptions)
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
        : this(WrapSources(sources), refreshOptions)
    {
    }

    internal MultiAuthorityConfigurationManager(
        IReadOnlyList<AuthoritySource> sources,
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
            .Select(static source => new AuthorityState(
                source.Authority.Trim().TrimEnd('/'),
                source.IssuerAliases ?? [],
                source.FetchAsync))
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
            throw firstFailure is null
                ? new OidcDiscoveryUnavailableException("No OIDC authorities are configured for metadata discovery.")
                : new OidcDiscoveryUnavailableException(firstFailure.Message, firstFailure);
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

    // A provider's tokens carry the issuer its discovery document advertises, which may spell the configured authority
    // differently (a trailing slash), so each issuer discovery accepted is valid beside the configured ones.
    internal void BindDiscoveredIssuers(TokenValidationParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.IssuerValidator = (issuer, _, validation) =>
            !validation.ValidateIssuer || IsConfiguredIssuer(issuer, validation) || _discoveredIssuers.Contains(issuer)
                ? issuer
                : throw new SecurityTokenInvalidIssuerException("The token issuer is not a configured identity provider.")
                {
                    InvalidIssuer = issuer,
                };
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
            return StoreRefreshedConfiguration(state, configuration) ? configuration : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordRefreshFailure(state, ex);
            return null;
        }
        finally
        {
            ClearInFlightRefresh(state);
        }
    }

    // Serves stale cached metadata immediately while coalescing scheduled background refreshes
    // with failure backoff so an unreachable IdP never stalls the authentication hot path.
    private async Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> GetOrFetchAuthorityAsync(
        AuthorityState state,
        CancellationToken cancel)
    {
        var cached = TryServeCachedAndScheduleRefresh(state);
        if (cached is not null)
        {
            return (cached, null);
        }

        if (TryDeferColdRetry(state))
        {
            return (null, null);
        }

        if (GetRecentIssuerMismatch(state) is { } issuerMismatch)
        {
            return (null, issuerMismatch);
        }

        return await FetchInitialColdAsync(state, cancel).ConfigureAwait(false);
    }

    private OpenIdConnectConfiguration? TryServeCachedAndScheduleRefresh(AuthorityState state)
    {
        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            if (state.CachedConfiguration is null)
            {
                return null;
            }

            var age = state.CachedAtUtc is { } cachedAt ? now - cachedAt : TimeSpan.MaxValue;
            var needsRefresh = state.RefreshRequested || age >= _automaticRefreshInterval;
            var backoffElapsed = state.NextScheduledRefreshAttemptUtc is null
                || now >= state.NextScheduledRefreshAttemptUtc.Value;

            if (needsRefresh && backoffElapsed && state.InFlightRefresh is not { IsCompleted: false })
            {
                state.InFlightRefresh = RunBackgroundRefreshAsync(state);
            }

            return state.CachedConfiguration;
        }
    }

    private async Task<OpenIdConnectConfiguration?> RunBackgroundRefreshAsync(AuthorityState state)
    {
        using var timeoutCts = new CancellationTokenSource(_refreshTimeout);
        try
        {
            var configuration = await state.FetchAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!StoreRefreshedConfiguration(state, configuration))
            {
                return null;
            }

            RebuildMergedFromCache();
            return configuration;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordRefreshFailure(state, ex);
            return null;
        }
        finally
        {
            ClearInFlightRefresh(state);
        }
    }

    // After a failed first load the authority is retried in the background while another authority can serve,
    // so requests for a reachable provider never wait for an unreachable one.
    private bool TryDeferColdRetry(AuthorityState state)
    {
        if (!_authorities.Any(other => other != state && other.HasCachedConfiguration))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            if (state.CachedConfiguration is not null || state.NextScheduledRefreshAttemptUtc is not { } retryAt)
            {
                return false;
            }

            if (now >= retryAt)
            {
                _ = StartOrJoinColdLoad(state);
            }

            return true;
        }
    }

    // Unlike an unreachable provider, a mismatched one answers the same on every request, so it is not asked again
    // before the retry time.
    private InvalidOperationException? GetRecentIssuerMismatch(AuthorityState state)
    {
        var now = _timeProvider.GetUtcNow();
        lock (state.Gate)
        {
            return now < state.NextScheduledRefreshAttemptUtc ? state.IssuerMismatch : null;
        }
    }

    // The caller holds the authority's gate. A fetch that completed synchronously is never joined.
    private Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> StartOrJoinColdLoad(AuthorityState state)
    {
        if (state.InFlightColdLoad is not { IsCompleted: false })
        {
            state.InFlightColdLoad = ExecuteInitialColdFetchAsync(state);
        }

        return state.InFlightColdLoad;
    }

    private async Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> FetchInitialColdAsync(
        AuthorityState state,
        CancellationToken cancel)
    {
        Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> fetchTask;
        lock (state.Gate)
        {
            if (state.CachedConfiguration is not null)
            {
                return (state.CachedConfiguration, null);
            }

            fetchTask = StartOrJoinColdLoad(state);
        }

        return await fetchTask.WaitAsync(cancel).ConfigureAwait(false);
    }

    private async Task<(OpenIdConnectConfiguration? Configuration, Exception? Failure)> ExecuteInitialColdFetchAsync(
        AuthorityState state)
    {
        using var timeoutCts = new CancellationTokenSource(_refreshTimeout);
        try
        {
            var fetched = await state.FetchAsync(timeoutCts.Token).ConfigureAwait(false);
            return StoreRefreshedConfiguration(state, fetched)
                ? (fetched, null)
                : (null, CreateIssuerMismatch());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordRefreshFailure(state, ex);
            return (null, ex);
        }
        finally
        {
            lock (state.Gate)
            {
                state.InFlightColdLoad = null;
            }
        }
    }
}
