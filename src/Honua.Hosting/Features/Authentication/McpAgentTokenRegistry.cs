// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Honua.Infrastructure.Authentication;

// Tracks SHA-256 fingerprints of bearer tokens validated on the MCP transport so replaying the same
// credential directly on REST/admin/data routes preserves agent classification even when replay
// protection is disabled or the IdP did not bind an MCP-specific audience.
internal sealed class McpAgentTokenRegistry(TimeProvider? clock = null)
{
    private const string BearerPrefix = "Bearer ";
    private const int PruneInterval = 64;
    private const int DefaultMaxEntries = 8192;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private int _registerCount;

    internal int MaxEntries { get; init; } = DefaultMaxEntries;

    public void RecordBearerFromRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ExtractBearerToken(context) is not { } token)
        {
            return;
        }

        RecordToken(token);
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

        var expiresAt = ResolveExpiry(token, now);
        _entries[Fingerprint(token)] = expiresAt;
    }

    public bool IsRecordedRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ExtractBearerToken(context) is { } token && IsRecordedToken(token);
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
            _entries.TryRemove(key, out _);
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
            // Non-JWT opaque bearer token: keep bounded default lifetime.
        }

        return fallback;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var entry in _entries)
        {
            if (entry.Value <= now)
            {
                _entries.TryRemove(entry.Key, out _);
            }
        }

        if (_entries.Count < MaxEntries)
        {
            return;
        }

        var excess = _entries.Count - MaxEntries + 1;
        foreach (var oldest in _entries.OrderBy(static pair => pair.Value).Take(excess))
        {
            _entries.TryRemove(oldest.Key, out _);
        }
    }

    private static string? ExtractBearerToken(HttpContext context)
    {
        var headers = context.Request.Headers.Authorization;
        for (var i = 0; i < headers.Count; i++)
        {
            var value = headers[i];
            if (!string.IsNullOrEmpty(value)
                && value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
                && value.Length > BearerPrefix.Length)
            {
                return value[BearerPrefix.Length..].Trim();
            }
        }

        return null;
    }

    private static string Fingerprint(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
