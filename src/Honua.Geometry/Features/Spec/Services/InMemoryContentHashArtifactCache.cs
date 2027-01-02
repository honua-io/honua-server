// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Domain;

namespace Honua.Core.Features.Spec.Services;

internal sealed class InMemoryContentHashArtifactCache : IContentHashArtifactCache
{
    internal const int MaxEntries = 2048;

    internal const long MaxTotalBytes = 512L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;

    // Running total of resident bytes, maintained incrementally on every add/overwrite/
    // remove so EnforceBudget can check the byte budget in O(1) instead of re-summing
    // every entry's Bytes.LongLength on every eviction step (which made a heavily
    // over-budget PutAsync O(n^2)). Best-effort/approximate under concurrent writers,
    // consistent with this cache's documented "OOM prevention, not cache optimality" goal.
    private long _totalBytes;

    public InMemoryContentHashArtifactCache(TimeProvider? timeProvider = null)
        : this(timeProvider, MaxEntries, MaxTotalBytes)
    {
    }

    internal InMemoryContentHashArtifactCache(TimeProvider? timeProvider, int maxEntries, long maxTotalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxEntries = maxEntries;
        _maxTotalBytes = maxTotalBytes;
    }

    internal int EntryCount => _entries.Count;

    internal long TotalBytes => Interlocked.Read(ref _totalBytes);

    internal bool ContainsKey(string contentHash) => _entries.ContainsKey(contentHash);

    public Task<CachedArtifactRef?> TryGetAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentHash);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_entries.TryGetValue(contentHash, out var entry))
        {
            return Task.FromResult<CachedArtifactRef?>(null);
        }

        if (IsExpired(entry))
        {
            RemoveEntry(contentHash, entry);
            return Task.FromResult<CachedArtifactRef?>(null);
        }

        return Task.FromResult<CachedArtifactRef?>(entry.Reference);
    }

    public Task<Stream?> OpenReadAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentHash);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_entries.TryGetValue(contentHash, out var entry))
        {
            return Task.FromResult<Stream?>(null);
        }

        if (IsExpired(entry))
        {
            RemoveEntry(contentHash, entry);
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new MemoryStream(entry.Bytes, writable: false);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<CachedArtifactRef> PutAsync(SpecArtifactPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        cancellationToken.ThrowIfCancellationRequested();

        // Cache keys are spec-derived; the executor declares the key via
        // payload.ContentHash and we trust it without re-hashing the body.
        var bytes = payload.Bytes.ToArray();
        if (bytes.LongLength > MaxTotalBytes)
        {
            throw new InvalidOperationException(
                $"Artifact payload size ({bytes.LongLength:N0} bytes) exceeds the cache budget ({MaxTotalBytes:N0} bytes).");
        }

        var producedAt = _timeProvider.GetUtcNow();
        DateTimeOffset? expiresAt = payload.Ttl is TimeSpan ttl ? producedAt + ttl : null;

        var reference = new CachedArtifactRef
        {
            ContentHash = payload.ContentHash,
            Uri = $"/v1/spec/artifact/{payload.ContentHash}",
            Bytes = bytes.LongLength,
            ProducedAt = producedAt,
            ExpiresAt = expiresAt,
            ContentType = payload.ContentType
        };

        var entry = new CacheEntry(reference, bytes);
        var byteDelta = UpsertEntry(payload.ContentHash, entry);
        Interlocked.Add(ref _totalBytes, byteDelta);

        // Opportunistically reclaim TTL-expired entries on write. Without this
        // sweep, a workload that keeps producing unique mutable-source hashes
        // leaves expired byte arrays resident until the same hash is read again
        // — which may never happen, because the same mutable source is unlikely
        // to rehash to a previously-cached key. The sweep is O(n) in the number
        // of entries, but only inspects TTL-backed ones and uses a conditional
        // TryRemove, so it is safe against concurrent reads on the live entries.
        SweepExpired(producedAt);

        // Enforce hard bounds so non-TTL (deterministic compute) entries do not
        // accumulate indefinitely in long-running servers.  After the TTL sweep
        // above, evict arbitrary entries until we are under both the count and
        // byte-budget ceilings.  ConcurrentDictionary offers no ordering, so
        // eviction is not strict LRU; the goal is OOM prevention, not cache
        // optimality.
        EnforceBudget();

        return Task.FromResult(reference);
    }

    private long UpsertEntry(string contentHash, CacheEntry entry)
    {
        while (true)
        {
            if (_entries.TryGetValue(contentHash, out var existing))
            {
                if (_entries.TryUpdate(contentHash, entry, existing))
                {
                    return entry.Bytes.LongLength - existing.Bytes.LongLength;
                }

                continue;
            }

            if (_entries.TryAdd(contentHash, entry))
            {
                return entry.Bytes.LongLength;
            }
        }
    }

    private bool IsExpired(CacheEntry entry)
    {
        return entry.Reference.ExpiresAt is DateTimeOffset expiry && expiry <= _timeProvider.GetUtcNow();
    }

    private void SweepExpired(DateTimeOffset asOf)
    {
        var expiredEntries = _entries.Where(kvp =>
            kvp.Value.Reference.ExpiresAt is DateTimeOffset expiry && expiry <= asOf);

        // Kept as an imperative loop (not a further Where): TryRemove below is a mutating,
        // side-effecting call, not a pure predicate, so folding it into a LINQ filter would
        // make the removal implicit and harder to follow.
        foreach (var kvp in (expiredEntries).Where(kvp => _entries.TryRemove(kvp)))
        {
            Interlocked.Add(ref _totalBytes, -kvp.Value.Bytes.LongLength);
        }
    }

    private void EnforceBudget()
    {
        // Fast-path: most calls are under budget. TotalBytes is an O(1) running
        // total (see _totalBytes) rather than a full re-sum of every entry, so
        // this check — and the loop below — no longer turn eviction into an
        // O(n^2) scan when heavily over budget.
        if (_entries.Count <= _maxEntries && TotalBytes <= _maxTotalBytes)
        {
            return;
        }

        // Evict entries one by one until we are within budget.  We snapshot
        // the keys once so that the loop terminates even under concurrent writes.
        foreach (var kvp in _entries)
        {
            if (_entries.Count <= _maxEntries && TotalBytes <= _maxTotalBytes)
            {
                break;
            }

            if (_entries.TryRemove(kvp))
            {
                Interlocked.Add(ref _totalBytes, -kvp.Value.Bytes.LongLength);
            }
        }
    }

    private void RemoveEntry(string contentHash, CacheEntry expected)
    {
        // Conditional remove keyed on the exact (contentHash, entry) pair so a
        // concurrent overwrite of this key is never double-subtracted.
        if (_entries.TryRemove(new KeyValuePair<string, CacheEntry>(contentHash, expected)))
        {
            Interlocked.Add(ref _totalBytes, -expected.Bytes.LongLength);
        }
    }

    private sealed record CacheEntry(CachedArtifactRef Reference, byte[] Bytes);
}
