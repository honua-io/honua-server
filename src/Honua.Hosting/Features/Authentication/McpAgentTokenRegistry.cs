// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Honua.Infrastructure.Authentication;

// Tracks SHA-256 fingerprints of authenticated credentials (bearer tokens and API keys) presented
// on the MCP transport so replaying the same credential directly on REST/admin/data routes via any
// transport (Authorization, X-API-Key, GeoServices authorization header, X-Honua-Token, ?token=, or a form token)
// preserves agent classification even when replay protection is disabled or no MCP audience is bound.
internal sealed class McpAgentTokenRegistry(TimeProvider? clock = null)
{
    private const string ApiKeyHeaderName = "X-API-Key";
    private const string HonuaTokenHeaderName = "X-Honua-Token";
    private const string QueryTokenName = "token";
    private const int PruneInterval = 64;
    private const int DefaultMaxEntries = 8192;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan ExpiredSweepInterval = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<TokenEntry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<TokenEntry> _lru = new();
    private DateTimeOffset _lastExpiredSweepUtc = DateTimeOffset.MinValue;
    private int _registerCount;

    private readonly record struct TokenEntry(string Key, DateTimeOffset ExpiresAt);

    internal int MaxEntries { get; init; } = DefaultMaxEntries;

    internal void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
            _lastExpiredSweepUtc = DateTimeOffset.MinValue;
        }
    }

    public void RecordAuthenticatedMcpRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        if (ExtractAuthenticatingCredential(context) is { } credential)
        {
            RecordToken(credential);
        }
    }

    public void RecordToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || MaxEntries <= 0)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var key = Fingerprint(token);
        var expiresAt = ResolveExpiry(token, now);
        var count = Interlocked.Increment(ref _registerCount);

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.ValueRef = new TokenEntry(key, expiresAt);
                _lru.Remove(existing);
                _lru.AddLast(existing);
                return;
            }

            if (count % PruneInterval == 0 ||
                (_entries.Count >= MaxEntries && now - _lastExpiredSweepUtc >= ExpiredSweepInterval))
            {
                RemoveExpiredLocked(now);
            }

            while (_entries.Count >= MaxEntries && _lru.First is { } oldest)
            {
                _lru.RemoveFirst();
                _entries.Remove(oldest.ValueRef.Key);
            }

            var node = _lru.AddLast(new TokenEntry(key, expiresAt));
            _entries[key] = node;
        }
    }

    public bool IsRecordedRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var credential in ExtractLookupCredentials(context))
        {
            if (IsRecordedToken(credential))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsRecordedToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var key = Fingerprint(token);
        var now = _clock.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                return false;
            }

            if (node.ValueRef.ExpiresAt <= now)
            {
                _lru.Remove(node);
                _entries.Remove(key);
                return false;
            }

            _lru.Remove(node);
            _lru.AddLast(node);
            return true;
        }
    }

    private DateTimeOffset ResolveExpiry(string token, DateTimeOffset now)
    {
        var fallback = now.Add(DefaultLifetime);
        try
        {
            var handler = new JsonWebTokenHandler();
            if (handler.CanReadToken(token))
            {
                var jwt = handler.ReadJsonWebToken(token);
                if (jwt.ValidTo != DateTime.MinValue)
                {
                    var validTo = new DateTimeOffset(DateTime.SpecifyKind(jwt.ValidTo, DateTimeKind.Utc));
                    var ceiling = now.Add(MaxLifetime);
                    return validTo > ceiling ? ceiling : validTo;
                }
            }
        }
        catch (ArgumentException)
        {
            // Non-JWT opaque token or API key: keep bounded default lifetime.
        }

        return fallback;
    }

    private void RemoveExpiredLocked(DateTimeOffset now)
    {
        _lastExpiredSweepUtc = now;
        var current = _lru.First;
        while (current is not null)
        {
            var next = current.Next;
            if (current.ValueRef.ExpiresAt <= now)
            {
                _lru.Remove(current);
                _entries.Remove(current.ValueRef.Key);
            }

            current = next;
        }
    }

    // Record only the single credential that authenticated the /mcp request. Unvalidated headers
    // such as X-Honua-Token (never an MCP auth transport) or extra query/header values must never
    // enter the bounded LRU and evict real agent credentials.
    private static string? ExtractAuthenticatingCredential(HttpContext context)
    {
        var scheme = ResolveAuthenticatingScheme(context);
        if (IsNonTokenScheme(scheme))
        {
            return null;
        }

        if (IsBearerOnlyScheme(scheme))
        {
            return ExtractSingleBearer(context.Request.Headers.Authorization);
        }

        if (string.Equals(scheme, AuthenticationExtensions.ApiKeyScheme, StringComparison.OrdinalIgnoreCase))
        {
            return ExtractSingleApiKey(context.Request.Headers)
                ?? ExtractSinglePortalCredential(context);
        }

        if (string.Equals(scheme, PortalTokenAuthenticationExtensions.PortalTokenScheme, StringComparison.OrdinalIgnoreCase))
        {
            return ExtractSinglePortalCredential(context);
        }

        return ExtractDefaultAuthenticatingCredential(context);
    }

    private static string? ResolveAuthenticatingScheme(HttpContext context)
        => context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Ticket?.AuthenticationScheme
            ?? CanonicalSecurityActor.FindStampedValue(context.User, CanonicalSecurityActor.AuthenticationSchemeClaim)
            ?? context.User.Identity?.AuthenticationType;

    private static bool IsNonTokenScheme(string? scheme)
        => string.Equals(scheme, OidcAuthenticationExtensions.AdminSessionScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, ClientCertificateAuthenticationDefaults.AuthenticationScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, ScopedJobAuthentication.Scheme, StringComparison.OrdinalIgnoreCase);

    private static bool IsBearerOnlyScheme(string? scheme)
        => string.Equals(scheme, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase);

    private static string? ExtractSinglePortalCredential(HttpContext context)
    {
        var headers = context.Request.Headers;
        return ExtractSingleDistinctValue(context.Request.Query[QueryTokenName])
            ?? ExtractSingleBearer(headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader])
            ?? ExtractSingleBearer(headers.Authorization)
            ?? ExtractFormToken(context);
    }

    private static string? ExtractDefaultAuthenticatingCredential(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (ExtractSingleBearer(headers.Authorization) is { } bearer)
        {
            return bearer;
        }

        if (ExtractSingleApiKey(headers) is { } apiKey)
        {
            return apiKey;
        }

        if (ExtractSingleBearer(headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader]) is { } gsrBearer)
        {
            return gsrBearer;
        }

        if (headers.Authorization.Count == 0
            && headers[ApiKeyHeaderName].Count == 0
            && ExtractSingleDistinctValue(context.Request.Query[QueryTokenName]) is { } queryToken)
        {
            return queryToken;
        }

        return ExtractFormToken(context);
    }

    private static string? ExtractFormToken(HttpContext context)
        => context.Features.Get<PresentedFormToken>() is { } form && !string.IsNullOrWhiteSpace(form.Token)
            ? form.Token.Trim()
            : null;

    private static string? ExtractSingleApiKey(IHeaderDictionary headers)
    {
        var explicitKey = headers[ApiKeyHeaderName];
        if (explicitKey.Count > 0)
        {
            return explicitKey.Count == 1 && explicitKey[0]?.Trim() is { Length: > 0 } trimmed
                ? trimmed
                : null;
        }

        return ExtractSingleDistinctCandidate(ExtractAuthorizationApiKeys(headers.Authorization));
    }

    private static string? ExtractSingleDistinctCandidate(IEnumerable<string> candidates)
    {
        string? matched = null;
        foreach (var candidate in candidates)
        {
            if (matched is not null && !string.Equals(matched, candidate, StringComparison.Ordinal))
            {
                return null;
            }

            matched = candidate;
        }

        return string.IsNullOrEmpty(matched) ? null : matched;
    }

    private static string? ExtractSingleBearer(StringValues values)
    {
        var inspection = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(values);
        return inspection.HasBearer
            && !inspection.HasMalformed
            && !inspection.HasConflict
            && !string.IsNullOrWhiteSpace(inspection.Token)
            ? inspection.Token
            : null;
    }

    private static string? ExtractSingleDistinctValue(StringValues values)
    {
        if (values.Count == 0 || values[0]?.Trim() is not { Length: > 0 } candidate)
        {
            return null;
        }

        for (var i = 1; i < values.Count; i++)
        {
            if (!string.Equals(candidate, values[i]?.Trim(), StringComparison.Ordinal))
            {
                return null;
            }
        }

        return candidate;
    }

    private static IEnumerable<string> ExtractLookupCredentials(HttpContext context)
    {
        var headers = context.Request.Headers;
        foreach (var bearer in ExtractBearerValues(headers.Authorization))
        {
            yield return bearer;
        }

        foreach (var apiKey in ExtractAuthorizationApiKeys(headers.Authorization))
        {
            yield return apiKey;
        }

        foreach (var bearer in ExtractBearerValues(headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader]))
        {
            yield return bearer;
        }

        foreach (var raw in ExtractHeaderValues(headers[ApiKeyHeaderName]))
        {
            yield return raw;
        }

        foreach (var raw in ExtractHeaderValues(headers[HonuaTokenHeaderName]))
        {
            yield return raw;
        }

        foreach (var queryToken in ExtractHeaderValues(context.Request.Query[QueryTokenName]))
        {
            yield return queryToken;
        }

        if (context.Features.Get<PresentedFormToken>() is { } form)
        {
            yield return form.Token;
        }
    }

    private static IEnumerable<string> ExtractAuthorizationApiKeys(Microsoft.Extensions.Primitives.StringValues values)
        => values
            .Select(static value => ApiKeyAuthenticationFailure.ReadAuthorizationSchemeApiKey(value)
                ?? ApiKeyAuthenticationFailure.ReadBasicAuthorizationPassword(value))
            .OfType<string>();

    private static IEnumerable<string> ExtractBearerValues(Microsoft.Extensions.Primitives.StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (value is null)
            {
                continue;
            }

            var inspection = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(
                new Microsoft.Extensions.Primitives.StringValues(value));
            if (inspection.HasBearer
                && !inspection.HasMalformed
                && !inspection.HasConflict
                && inspection.Token is not null)
            {
                yield return inspection.Token;
            }
        }
    }

    private static IEnumerable<string> ExtractHeaderValues(Microsoft.Extensions.Primitives.StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var trimmed = values[i]?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                yield return trimmed;
            }
        }
    }

    private static string Fingerprint(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
