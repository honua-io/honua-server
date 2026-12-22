// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;

namespace Honua.Server.Features.Admin;

// Re-verifies an interactive Console OIDC session with the upstream IdP when its ID token expires,
// advancing CredentialExpiresAt only when the IdP issues a fresh, matching ID token.
internal sealed class AdminOidcSessionRefresher(
    AdminAuthSessionStore sessionStore,
    IOptions<OidcAuthenticationOptions> oidcOptions,
    IHttpClientFactory httpClientFactory,
    ILeaseStore? leases = null) : IAdminOidcSessionRefresher
{
    // The exchange ends before its lease can expire, so a refresh token is never in use on two nodes.
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeasePollInterval = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<string, LockEntry> _sessionLocks = new(StringComparer.Ordinal);

    private static DateTimeOffset UtcNow(HttpContext context)
        => (context.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    private static ILogger<AdminAuthEndpoints.AdminAuthEndpointsLog> ResolveLogger(HttpContext context)
        => context.RequestServices.GetRequiredService<ILogger<AdminAuthEndpoints.AdminAuthEndpointsLog>>();

    public async Task<AdminAuthAuthenticatedSession?> TryRefreshAsync(
        AdminOidcSessionRefreshRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var lockKey = LogValueRedactor.Hash(request.SessionId);
        var entry = AcquireLockEntry(lockKey);
        var acquired = false;
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            return await RefreshAcrossNodesAsync(request, lockKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                entry.Semaphore.Release();
            }

            ReleaseLockEntry(lockKey, entry);
        }
    }

    private async Task<AdminAuthAuthenticatedSession?> RefreshAcrossNodesAsync(
        AdminOidcSessionRefreshRequest request,
        string lockKey,
        CancellationToken cancellationToken)
    {
        if (leases is null)
        {
            return await RefreshLockedAsync(request, cancellationToken).ConfigureAwait(false);
        }

        using var lease = new LeaseHolder(leases, $"admin-session-refresh:{lockKey}", LeaseDuration);
        await WaitForLeaseAsync(lease, cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshLockedAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await lease.ReleaseAsync().ConfigureAwait(false);
        }
    }

    private static async Task WaitForLeaseAsync(LeaseHolder lease, CancellationToken cancellationToken)
    {
        var waitingSince = Stopwatch.GetTimestamp();
        while (!await lease.TryAcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Stopwatch.GetElapsedTime(waitingSince) >= LeaseDuration)
            {
                throw new AdminSessionVerificationUnavailableException(
                    "The admin session refresh lease could not be acquired.");
            }

            await Task.Delay(LeasePollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AdminAuthAuthenticatedSession?> RefreshLockedAsync(
        AdminOidcSessionRefreshRequest request,
        CancellationToken cancellationToken)
    {
        var current = await sessionStore.GetAuthenticatedSessionAsync(request.SessionId, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            return null;
        }

        var now = UtcNow(request.Context);
        if (!current.RequiresIdpRefresh(now))
        {
            return current;
        }

        if (string.IsNullOrWhiteSpace(current.RefreshToken)
            || !OidcProviderCatalog.TryResolveProvider(oidcOptions.Value, current.ProviderKey, out var provider)
            || string.IsNullOrWhiteSpace(provider.Authority)
            || string.IsNullOrWhiteSpace(provider.ClientId))
        {
            return null;
        }

        return await ExchangeWithinTimeoutAsync(new RefreshExecutionContext(request, current, provider), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AdminAuthAuthenticatedSession?> ExchangeWithinTimeoutAsync(
        RefreshExecutionContext execution,
        CancellationToken cancellationToken)
    {
        using var exchangeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        exchangeTimeout.CancelAfter(ExchangeTimeout);
        try
        {
            return await ExchangeAndPersistAsync(execution, exchangeTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsProviderFault(ex))
        {
            AdminAuthLog.RequestTokenFailed(ResolveLogger(execution.Request.Context), execution.Provider.Key, ex);
            throw new AdminSessionVerificationUnavailableException(
                "The identity provider could not verify the admin session.", ex);
        }
    }

    private static bool IsProviderFault(Exception exception)
        => exception is HttpRequestException or IOException or OperationCanceledException or JsonException
            or InvalidOperationException or BrokenCircuitException;

    private static bool IsTemporaryRefusal(HttpStatusCode status)
        => (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;

    private async Task<AdminAuthAuthenticatedSession?> ExchangeAndPersistAsync(
        RefreshExecutionContext execution,
        CancellationToken cancellationToken)
    {
        var context = execution.Request.Context;
        var networkPolicy = AdminAuthEndpoints.ResolveDiscoveryNetworkPolicy(context);
        var discovery = await ResolveValidatedDiscoveryAsync(execution, networkPolicy, cancellationToken)
            .ConfigureAwait(false);
        if (discovery is null)
        {
            return null;
        }

        var tokenResponse = await PostRefreshGrantAsync(discovery.TokenEndpoint, execution, cancellationToken)
            .ConfigureAwait(false);
        if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.IdToken))
        {
            return null;
        }

        return await ValidateAndPersistRefreshAsync(
            execution,
            new RefreshValidationInput(discovery, tokenResponse, networkPolicy),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdminAuthOidcDiscoveryDocument?> ResolveValidatedDiscoveryAsync(
        RefreshExecutionContext execution,
        AdminAuthEndpoints.DiscoveryNetworkPolicy networkPolicy,
        CancellationToken cancellationToken)
    {
        var discoveryPolicy = AdminAuthEndpoints.BuildAuthorityDiscoveryPolicy(
            execution.Request.Context,
            AdminAuthEndpoints.ResolveRedirectHttpsPolicy(oidcOptions.Value));
        var discovery = await AdminAuthEndpoints.GetDiscoveryDocumentAsync(
            httpClientFactory,
            new AdminAuthEndpoints.AdminDiscoveryFetchRequest(execution.Provider.Authority!, discoveryPolicy),
            cancellationToken).ConfigureAwait(false);

        var tokenPolicy = AdminAuthEndpoints.BuildDiscoveryEndpointPolicy(
            discovery.TokenEndpoint,
            execution.Provider,
            new AdminAuthEndpoints.AdminDiscoveryPolicyOptions(oidcOptions.Value, networkPolicy));
        if (!await PortalOAuthBroker.IsValidDiscoveryEndpointAsync(discovery.TokenEndpoint, tokenPolicy, cancellationToken)
                .ConfigureAwait(false))
        {
            AdminAuthLog.MissingTokenEndpoint(ResolveLogger(execution.Request.Context), execution.Provider.Key);
            return null;
        }

        return discovery;
    }

    private async Task<AdminAuthAuthenticatedSession?> ValidateAndPersistRefreshAsync(
        RefreshExecutionContext execution,
        RefreshValidationInput input,
        CancellationToken cancellationToken)
    {
        var validatedClaims = await AdminAuthEndpoints.ValidateAdminSessionIdTokenAsync(
            new AdminAuthEndpoints.AdminIdTokenValidationContext
            {
                HttpClientFactory = httpClientFactory,
                Discovery = input.Discovery,
                Provider = execution.Provider,
                OidcOptions = oidcOptions.Value,
                IdToken = input.TokenResponse.IdToken,
                RequireNonce = false,
                NetworkPolicy = input.NetworkPolicy,
            },
            cancellationToken).ConfigureAwait(false);
        if (validatedClaims is null
            || !MatchesOriginalIdentity(validatedClaims, execution.Session.Claims)
            || !AdminAuthClaimsProjector.TryProjectValidatedClaims(validatedClaims, out var sessionClaims))
        {
            AdminAuthLog.InvalidTokenProjection(ResolveLogger(execution.Request.Context), execution.Provider.Key);
            return null;
        }

        return await PersistRefreshedSessionAsync(
            execution,
            new RefreshedTokenResult(input.TokenResponse, validatedClaims, sessionClaims),
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record RefreshValidationInput(
        AdminAuthOidcDiscoveryDocument Discovery,
        AdminAuthTokenResponse TokenResponse,
        AdminAuthEndpoints.DiscoveryNetworkPolicy NetworkPolicy);

    private async Task<AdminAuthTokenResponse?> PostRefreshGrantAsync(
        string tokenEndpoint,
        RefreshExecutionContext execution,
        CancellationToken cancellationToken)
    {
        var provider = execution.Provider;
        var formValues = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = execution.Session.RefreshToken!,
            ["client_id"] = provider.ClientId!,
        };
        if (!string.IsNullOrWhiteSpace(provider.ClientSecret))
        {
            formValues["client_secret"] = provider.ClientSecret;
        }

        var client = httpClientFactory.CreateClient(AdminAuthEndpoints.AdminAuthHttpClient);
        using var content = new FormUrlEncodedContent(formValues);
        using var response = await client.PostAsync(tokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            AdminAuthLog.TokenRequestFailed(ResolveLogger(execution.Request.Context), provider.Key, (int)response.StatusCode);
            if (IsTemporaryRefusal(response.StatusCode))
            {
                response.EnsureSuccessStatusCode();
            }

            return null;
        }

        return await response.Content.ReadFromJsonAsync(
            AdminAuthJsonContext.Default.AdminAuthTokenResponse,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdminAuthAuthenticatedSession?> PersistRefreshedSessionAsync(
        RefreshExecutionContext execution,
        RefreshedTokenResult refreshed,
        CancellationToken cancellationToken)
    {
        var now = UtcNow(execution.Request.Context);
        var nextCredentialExpiresAt = AdminAuthEndpoints.ResolveSessionExpiration(
            refreshed.TokenResponse.ExpiresIn,
            refreshed.ValidatedClaims,
            now);
        if (nextCredentialExpiresAt > execution.Session.ExpiresAt)
        {
            nextCredentialExpiresAt = execution.Session.ExpiresAt;
        }

        if (nextCredentialExpiresAt <= now)
        {
            return null;
        }

        var updated = BuildRefreshedSession(execution.Session, refreshed, nextCredentialExpiresAt);
        var persisted = await sessionStore.UpdateAuthenticatedSessionAsync(execution.Request.SessionId, updated, cancellationToken)
            .ConfigureAwait(false);
        return persisted ? updated : null;
    }

    private static AdminAuthAuthenticatedSession BuildRefreshedSession(
        AdminAuthAuthenticatedSession original,
        RefreshedTokenResult refreshed,
        DateTimeOffset nextCredentialExpiresAt) => new()
        {
            Origin = original.Origin,
            ProviderKey = original.ProviderKey,
            AccessToken = string.IsNullOrWhiteSpace(refreshed.TokenResponse.AccessToken)
                ? original.AccessToken
                : refreshed.TokenResponse.AccessToken,
            IdToken = refreshed.TokenResponse.IdToken,
            RefreshToken = string.IsNullOrWhiteSpace(refreshed.TokenResponse.RefreshToken)
                ? original.RefreshToken
                : refreshed.TokenResponse.RefreshToken.Trim(),
            CredentialExpiresAt = nextCredentialExpiresAt,
            IssuedAt = original.IssuedAt,
            Claims = refreshed.SessionClaims.ToArray(),
            ExpiresAt = original.ExpiresAt,
        };

    private static bool MatchesOriginalIdentity(
        IReadOnlyList<Claim> refreshedClaims,
        IReadOnlyList<AdminAuthSessionClaim> originalClaims)
    {
        var originalSub = FindClaim(originalClaims, ClaimTypes.NameIdentifier)
            ?? FindClaim(originalClaims, JwtRegisteredClaimNames.Sub);
        var refreshedSub = FindClaim(refreshedClaims, ClaimTypes.NameIdentifier)
            ?? FindClaim(refreshedClaims, JwtRegisteredClaimNames.Sub);
        if (string.IsNullOrWhiteSpace(originalSub)
            || !string.Equals(originalSub, refreshedSub, StringComparison.Ordinal))
        {
            return false;
        }

        var originalIssuer = FindClaim(originalClaims, JwtRegisteredClaimNames.Iss);
        var refreshedIssuer = FindClaim(refreshedClaims, JwtRegisteredClaimNames.Iss);
        return string.IsNullOrWhiteSpace(originalIssuer)
            || string.Equals(originalIssuer.TrimEnd('/'), refreshedIssuer?.TrimEnd('/'), StringComparison.Ordinal);
    }

    private static string? FindClaim(IReadOnlyList<AdminAuthSessionClaim> claims, string type)
    {
        foreach (var claim in claims)
        {
            if (string.Equals(claim.Type, type, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(claim.Value))
            {
                return claim.Value;
            }
        }

        return null;
    }

    private static string? FindClaim(IReadOnlyList<Claim> claims, string type)
    {
        foreach (var claim in claims)
        {
            if (string.Equals(claim.Type, type, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(claim.Value))
            {
                return claim.Value;
            }
        }

        return null;
    }

    private LockEntry AcquireLockEntry(string key)
    {
        while (true)
        {
            var entry = _sessionLocks.GetOrAdd(key, static _ => new LockEntry());
            if (entry.TryIncrement())
            {
                return entry;
            }

            // Evict the retired entry so callers do not spin waiting for the releaser.
            _sessionLocks.TryRemove(new KeyValuePair<string, LockEntry>(key, entry));
        }
    }

    private void ReleaseLockEntry(string key, LockEntry entry)
    {
        if (entry.DecrementAndCheckLast())
        {
            _sessionLocks.TryRemove(new KeyValuePair<string, LockEntry>(key, entry));
            entry.Semaphore.Dispose();
        }
    }

    private sealed record RefreshExecutionContext(
        AdminOidcSessionRefreshRequest Request,
        AdminAuthAuthenticatedSession Session,
        OidcProviderRegistration Provider);

    private sealed record RefreshedTokenResult(
        AdminAuthTokenResponse TokenResponse,
        IReadOnlyList<Claim> ValidatedClaims,
        IReadOnlyList<AdminAuthSessionClaim> SessionClaims);

    private sealed class LockEntry
    {
        private int _refCount;

        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public bool TryIncrement()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current < 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool DecrementAndCheckLast()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                var next = current == 1 ? -1 : current - 1;
                if (Interlocked.CompareExchange(ref _refCount, next, current) == current)
                {
                    return next < 0;
                }
            }
        }
    }
}
