// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Security;
using System.Text.Json.Serialization.Metadata;

namespace Honua.Infrastructure.Authentication;

// Sessions live in the shared token store, so a sign-in on one node is honoured on every node and a
// sign-out is effective on the next request anywhere.
internal sealed partial class AdminAuthSessionStore(
    ISecurityTokenStore tokens,
    ILogger<AdminAuthSessionStore> logger,
    TimeProvider? timeProvider = null)
{
    public const string PendingSessionCookieName = "honua_admin_login";
    public const string AuthSessionCookieName = "honua_admin_session";

    private const string PendingSessionFamily = "pending";
    private const string AuthSessionFamily = "session";
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<string> CreatePendingSessionAsync(
        string providerKey,
        string state,
        string codeVerifier,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken) => CreatePendingSessionAsync(new AdminAuthPendingSession
        {
            ProviderKey = providerKey,
            State = state,
            CodeVerifier = codeVerifier,
            ExpiresAt = expiresAt
        }, cancellationToken);

    public async Task<string> CreatePendingSessionAsync(AdminAuthPendingSession session, CancellationToken cancellationToken)
    {
        var sessionId = CreateSessionId();
        await SetAsync(
            new SecurityTokenKey(SecurityTokenKind.AdminPendingSignIn, sessionId),
            StoredSession.Of(session, AdminAuthSessionStoreJsonContext.Default.AdminAuthPendingSession, session.ExpiresAt),
            cancellationToken).ConfigureAwait(false);

        return sessionId;
    }

    public async Task<AdminAuthPendingSession?> GetPendingSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        return await GetAsync(
            SecurityTokenKind.AdminPendingSignIn,
            sessionId,
            AdminAuthSessionStoreJsonContext.Default.AdminAuthPendingSession,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RemovePendingSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await tokens.RevokeAsync(new SecurityTokenKey(SecurityTokenKind.AdminPendingSignIn, sessionId), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            // A pending sign-in that could not be removed expires on its own within minutes.
            AdminAuthSessionLog.DistributedCacheRemoveFailed(logger, PendingSessionFamily, LogValueRedactor.Hash(sessionId), storeFailure);
        }
    }

    public Task<string> CreateAuthenticatedSessionAsync(
        string providerKey,
        string accessToken,
        string? idToken,
        IReadOnlyList<AdminAuthSessionClaim> claims,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
        => CreateAuthenticatedSessionAsync(new AdminAuthAuthenticatedSession
        {
            ProviderKey = providerKey,
            AccessToken = accessToken,
            IdToken = idToken,
            Claims = claims.ToArray(),
            ExpiresAt = expiresAt
        }, cancellationToken);

    public async Task<string> CreateAuthenticatedSessionAsync(
        AdminAuthAuthenticatedSession session, CancellationToken cancellationToken)
    {
        var sessionId = CreateSessionId();
        var stamped = session.IssuedAt is null
            ? new AdminAuthAuthenticatedSession
            {
                Origin = session.Origin,
                ProviderKey = session.ProviderKey,
                AccessToken = session.AccessToken,
                IdToken = session.IdToken,
                RefreshToken = session.RefreshToken,
                CredentialExpiresAt = session.CredentialExpiresAt,
                IssuedAt = _timeProvider.GetUtcNow(),
                AdminPasswordVersion = session.AdminPasswordVersion,
                Claims = session.Claims,
                ExpiresAt = session.ExpiresAt,
            }
            : session;

        await SetAsync(
            new SecurityTokenKey(SecurityTokenKind.AdminSession, sessionId),
            StoredSession.Of(stamped, AdminAuthSessionStoreJsonContext.Default.AdminAuthAuthenticatedSession, stamped.ExpiresAt),
            cancellationToken).ConfigureAwait(false);

        return sessionId;
    }

    public Task<bool> UpdateAuthenticatedSessionAsync(
        string sessionId,
        AdminAuthAuthenticatedSession session,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(session);
        var stored = StoredSession.Of(session, AdminAuthSessionStoreJsonContext.Default.AdminAuthAuthenticatedSession, session.ExpiresAt);
        return tokens.TryUpdateAsync(
            new SecurityTokenKey(SecurityTokenKind.AdminSession, sessionId),
            stored.Payload,
            stored.ExpiresAt - _timeProvider.GetUtcNow(),
            cancellationToken);
    }

    public async Task<AdminAuthAuthenticatedSession?> GetAuthenticatedSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        return await GetAsync(
            SecurityTokenKind.AdminSession,
            sessionId,
            AdminAuthSessionStoreJsonContext.Default.AdminAuthAuthenticatedSession,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAuthenticatedSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await tokens.RevokeAsync(new SecurityTokenKey(SecurityTokenKind.AdminSession, sessionId), cancellationToken)
                .ConfigureAwait(false);
            await tokens.RevokeAsync(BearerBindingKey(DeriveBearerBinding(sessionId)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            // A sign-out that cannot be confirmed must not look like success.
            AdminAuthSessionLog.DistributedCacheRemoveFailed(logger, AuthSessionFamily, LogValueRedactor.Hash(sessionId), storeFailure);
            throw new ServiceUnavailableException("The shared admin session could not be revoked.", storeFailure);
        }
    }

    // Operator bearers minted from a session carry this binding, so ending the session ends them too.
    // The binding is a one-way derivation: a bearer holder cannot recover the session cookie from it.
    public async Task<string> BindOperatorBearerAsync(
        string sessionId, DateTimeOffset sessionExpiresAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var binding = DeriveBearerBinding(sessionId);
        try
        {
            await tokens.StoreAsync(BearerBindingKey(binding), ReadOnlyMemory<byte>.Empty,
                sessionExpiresAt - _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            // A bearer that sign-out could not end must not be issued.
            throw new ServiceUnavailableException("The shared admin session could not be updated.", storeFailure);
        }

        return binding;
    }

    public async Task<bool> IsOperatorBearerBindingLiveAsync(string binding, CancellationToken cancellationToken)
    {
        try
        {
            return await tokens.FindAsync(BearerBindingKey(binding), cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            // A binding that cannot be read is an outage, not a revoked bearer.
            throw new ServiceUnavailableException("The shared admin session could not be read.", storeFailure);
        }
    }

    internal async Task<bool> IsPrincipalRevokedAsync(
        PrincipalRevocationCheck check, CancellationToken cancellationToken)
    {
        var key = ResolveRevocationKey(check);
        if (key is null)
        {
            return false;
        }

        try
        {
            return await PortalOAuthStore.IsPrincipalRevokedMarkerActiveAsync(
                tokens,
                new PortalOAuthStore.PrincipalRevocationMarkerQuery
                {
                    PrincipalKey = key,
                    IssuedAt = check.IssuedAt,
                    Now = _timeProvider.GetUtcNow(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            throw new ServiceUnavailableException("The shared admin session could not be read.", storeFailure);
        }
    }

    private static string? ResolveRevocationKey(PrincipalRevocationCheck check)
    {
        var subject = FindClaim(check.Claims, System.Security.Claims.ClaimTypes.NameIdentifier)
            ?? FindClaim(check.Claims, "sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var issuer = !string.IsNullOrWhiteSpace(check.SubjectIssuer)
            ? check.SubjectIssuer.Trim()
            : FindClaim(check.Claims, OwnerIdentityScope.SubjectIssuerClaim)
                ?? FindClaim(check.Claims, "iss");
        return string.IsNullOrWhiteSpace(issuer) ? subject.Trim() : issuer.Trim() + "|" + subject.Trim();
    }

    private static string? FindClaim(IReadOnlyList<AdminAuthSessionClaim> claims, string type)
        => claims.FirstOrDefault(claim => string.Equals(claim.Type, type, StringComparison.OrdinalIgnoreCase))?.Value;

    internal static string DeriveBearerBinding(string sessionId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("honua-operator-bearer-binding:" + sessionId)))
            .ToLowerInvariant();

    private static SecurityTokenKey BearerBindingKey(string binding)
        => new(SecurityTokenKind.AdminSessionBearerBinding, binding);

    public async Task<AdminAuthAuthenticatedSession?> GetInteractiveSessionForApprovalAsync(
        string? sessionId, CancellationToken cancellationToken)
    {
        var session = await GetAuthenticatedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session?.Origin is not (AdminAuthSessionOrigin.InteractiveOidc or AdminAuthSessionOrigin.Builtin))
        {
            return null;
        }

        return session.EffectiveCredentialExpiresAt > _timeProvider.GetUtcNow() ? session : null;
    }

    // A session another node will not see must not look created, so a store failure reaches the caller.
    private Task SetAsync(SecurityTokenKey key, StoredSession session, CancellationToken cancellationToken)
        => tokens.StoreAsync(key, session.Payload, session.ExpiresAt - _timeProvider.GetUtcNow(), cancellationToken);

    private readonly record struct StoredSession(byte[] Payload, DateTimeOffset ExpiresAt)
    {
        public static StoredSession Of<T>(T value, JsonTypeInfo<T> typeInfo, DateTimeOffset expiresAt)
            => new(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo), expiresAt);
    }

    private async Task<T?> GetAsync<T>(
        SecurityTokenKind kind,
        string? sessionId,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
        where T : AdminAuthSessionState
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        StoredSecurityToken? stored;
        try
        {
            stored = await tokens.FindAsync(new SecurityTokenKey(kind, sessionId), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            // A session that cannot be read is an outage, not a signed-out caller.
            throw new ServiceUnavailableException("The shared admin session could not be read.", storeFailure);
        }

        if (stored is null)
        {
            return null;
        }

        var session = JsonSerializer.Deserialize(stored.Payload, typeInfo);
        return session is null || session.ExpiresAt <= _timeProvider.GetUtcNow() ? null : session;
    }

    private static string CreateSessionId()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    }

}

internal enum AdminAuthSessionOrigin
{
    Unknown,
    InteractiveOidc,
    Builtin
}

internal abstract class AdminAuthSessionState
{
    public DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class AdminAuthPendingSession : AdminAuthSessionState
{
    public required string ProviderKey { get; init; }

    public required string State { get; init; }

    public required string CodeVerifier { get; init; }

    public string? Nonce { get; init; }

    public string ReturnTo { get; init; } = "/console/";
}

internal sealed class AdminAuthAuthenticatedSession : AdminAuthSessionState
{
    public AdminAuthSessionOrigin Origin { get; init; }

    public required string ProviderKey { get; init; }

    public required string AccessToken { get; init; }

    public string? IdToken { get; init; }

    // Stored server-side only; never serialized to browser responses or cookies.
    public string? RefreshToken { get; init; }

    // When set, marks when the upstream IdP credential must be re-verified before continuing the session.
    public DateTimeOffset? CredentialExpiresAt { get; init; }

    public DateTimeOffset? IssuedAt { get; init; }

    // Set on a Builtin session: the version of the administrator password that opened it.
    public string? AdminPasswordVersion { get; init; }

    public required AdminAuthSessionClaim[] Claims { get; init; }

    [JsonIgnore]
    internal DateTimeOffset EffectiveCredentialExpiresAt => CredentialExpiresAt ?? ExpiresAt;

    internal bool RequiresIdpRefresh(DateTimeOffset now)
        => Origin == AdminAuthSessionOrigin.InteractiveOidc
            && CredentialExpiresAt is { } credentialExpiresAt
            && credentialExpiresAt <= now;
}

internal sealed record PrincipalRevocationCheck
{
    public required IReadOnlyList<AdminAuthSessionClaim> Claims { get; init; }

    public string? SubjectIssuer { get; init; }

    public required DateTimeOffset IssuedAt { get; init; }
}

internal sealed class AdminAuthSessionClaim
{
    public required string Type { get; init; }

    public required string Value { get; init; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AdminAuthPendingSession))]
[JsonSerializable(typeof(AdminAuthAuthenticatedSession))]
[JsonSerializable(typeof(AdminAuthSessionClaim))]
[JsonSerializable(typeof(AdminAuthSessionClaim[]))]
internal sealed partial class AdminAuthSessionStoreJsonContext : JsonSerializerContext
{
}
