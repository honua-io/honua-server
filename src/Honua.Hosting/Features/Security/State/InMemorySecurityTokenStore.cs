// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Infrastructure.Security;

// For a host with no system database, which is one process by definition, and for tests.
internal sealed class InMemorySecurityTokenStore(TimeProvider? timeProvider = null) : ISecurityTokenStore
{
    private static readonly TimeSpan SweepCooldown = TimeSpan.FromMilliseconds(50);

    private readonly ConcurrentDictionary<SecurityTokenKey, StoredSecurityToken> _tokens = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private long _earliestExpiryTicks = DateTimeOffset.MaxValue.Ticks;
    private long _nextSweepAtTicks = DateTimeOffset.MinValue.Ticks;
    private int _sweeping;

    internal int Count => _tokens.Count;

    public Task StoreAsync(SecurityTokenKey key, ReadOnlyMemory<byte> payload, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        PruneExpiredIfDue(now);
        var expiresAt = now.Add(lifetime);
        _tokens[key] = new StoredSecurityToken(payload.ToArray(), expiresAt);
        RecordExpiry(expiresAt);
        return Task.CompletedTask;
    }

    public Task<bool> TryUpdateAsync(SecurityTokenKey key, ReadOnlyMemory<byte> payload, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        PruneExpiredIfDue(now);
        var payloadCopy = payload.ToArray();
        var expiresAt = now.Add(lifetime);

        while (true)
        {
            if (!_tokens.TryGetValue(key, out var existing))
            {
                return Task.FromResult(false);
            }

            if (!IsLive(existing))
            {
                _tokens.TryRemove(new KeyValuePair<SecurityTokenKey, StoredSecurityToken>(key, existing));
                return Task.FromResult(false);
            }

            var updated = new StoredSecurityToken(payloadCopy, expiresAt);
            if (_tokens.TryUpdate(key, updated, existing))
            {
                RecordExpiry(expiresAt);
                return Task.FromResult(true);
            }
        }
    }

    public Task<StoredSecurityToken?> FindAsync(SecurityTokenKey key, CancellationToken cancellationToken)
    {
        if (!_tokens.TryGetValue(key, out var token))
        {
            return Task.FromResult<StoredSecurityToken?>(null);
        }

        if (IsLive(token))
        {
            return Task.FromResult<StoredSecurityToken?>(token);
        }

        _tokens.TryRemove(new KeyValuePair<SecurityTokenKey, StoredSecurityToken>(key, token));
        return Task.FromResult<StoredSecurityToken?>(null);
    }

    public Task<StoredSecurityToken?> ConsumeAsync(SecurityTokenKey key, CancellationToken cancellationToken)
        => Task.FromResult(_tokens.TryRemove(key, out var token) && IsLive(token) ? token : null);

    public Task RestoreAsync(SecurityTokenKey key, StoredSecurityToken token, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        PruneExpiredIfDue(now);
        _tokens[key] = token;
        RecordExpiry(token.ExpiresAt);
        return Task.CompletedTask;
    }

    public Task RevokeAsync(SecurityTokenKey key, CancellationToken cancellationToken)
    {
        _tokens.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    private bool IsLive(StoredSecurityToken token) => token.ExpiresAt > _timeProvider.GetUtcNow();

    private void RecordExpiry(DateTimeOffset expiresAt)
    {
        var ticks = expiresAt.UtcTicks;
        while (true)
        {
            var current = Volatile.Read(ref _earliestExpiryTicks);
            if (ticks >= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _earliestExpiryTicks, ticks, current) == current)
            {
                return;
            }
        }
    }

    private void PruneExpiredIfDue(DateTimeOffset now)
    {
        var nowTicks = now.UtcTicks;
        if (nowTicks < Volatile.Read(ref _earliestExpiryTicks)
            || nowTicks < Volatile.Read(ref _nextSweepAtTicks))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var minLiveTicks = DateTimeOffset.MaxValue.Ticks;
            foreach (var entry in _tokens)
            {
                if (entry.Value.ExpiresAt <= now)
                {
                    _tokens.TryRemove(entry);
                }
                else if (entry.Value.ExpiresAt.UtcTicks < minLiveTicks)
                {
                    minLiveTicks = entry.Value.ExpiresAt.UtcTicks;
                }
            }

            Volatile.Write(ref _earliestExpiryTicks, minLiveTicks);
            Volatile.Write(ref _nextSweepAtTicks, now.Add(SweepCooldown).UtcTicks);
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }
}
