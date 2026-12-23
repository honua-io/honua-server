// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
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

        foreach (var credential in ExtractCredentials(context))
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
        foreach (var credential in ExtractCredentials(context))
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

    private static IEnumerable<string> ExtractCredentials(HttpContext context)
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
