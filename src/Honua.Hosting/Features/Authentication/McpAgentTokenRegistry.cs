// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Honua.Infrastructure.Authentication;

// Tracks SHA-256 fingerprints of authenticated credentials (bearer tokens and API keys) presented
// on the MCP transport so replaying the same credential directly on REST/admin/data routes via any
// transport (Authorization, X-API-Key, GeoServices authorization header, X-Honua-Token, or ?token=)
// preserves agent classification even when replay protection is disabled or no MCP audience is bound.
internal sealed class McpAgentTokenRegistry(TimeProvider? clock = null)
{
    private const string BearerPrefix = "Bearer ";
    private const string ApiKeyHeaderName = "X-API-Key";
    private const string HonuaTokenHeaderName = "X-Honua-Token";
    private const string QueryTokenName = "token";
    private const int PruneInterval = 64;
    private const int DefaultMaxEntries = 8192;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private int _registerCount;

    internal int MaxEntries { get; init; } = DefaultMaxEntries;

    internal void Clear() => _entries.Clear();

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
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var count = Interlocked.Increment(ref _registerCount);
        if (_entries.Count >= MaxEntries || count % PruneInterval == 0)
        {
            Prune(now);
        }

        _entries[Fingerprint(token)] = ResolveExpiry(token, now);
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
        if (!_entries.TryGetValue(key, out var expiresAt))
        {
            return false;
        }

        if (expiresAt <= _clock.GetUtcNow())
        {
            // Value-matched removal avoids deleting an entry refreshed concurrently.
            _entries.TryRemove(new KeyValuePair<string, DateTimeOffset>(key, expiresAt));
            return false;
        }

        return true;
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

    private void Prune(DateTimeOffset now)
    {
        foreach (var entry in _entries)
        {
            if (entry.Value <= now)
            {
                _entries.TryRemove(entry);
            }
        }

        if (_entries.Count < MaxEntries)
        {
            return;
        }

        var excess = _entries.Count - MaxEntries + 1;
        foreach (var oldest in _entries.OrderBy(static pair => pair.Value).Take(excess))
        {
            _entries.TryRemove(oldest);
        }
    }

    private static IEnumerable<string> ExtractCredentials(HttpContext context)
    {
        var headers = context.Request.Headers;
        foreach (var bearer in ExtractBearerValues(headers.Authorization))
        {
            yield return bearer;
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
    }

    private static IEnumerable<string> ExtractBearerValues(Microsoft.Extensions.Primitives.StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (!string.IsNullOrEmpty(value)
                && value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
                && value.Length > BearerPrefix.Length)
            {
                var trimmed = value[BearerPrefix.Length..].Trim();
                if (trimmed.Length > 0)
                {
                    yield return trimmed;
                }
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
