// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Capabilities;

public sealed class InMemoryCapabilitiesOmissionStore : ICapabilitiesOmissionStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<CapabilitiesOmissionKey, CapabilitiesOmissionEntry> _entries = [];
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _entryTtl;
    private readonly int _maxEntries;

    public InMemoryCapabilitiesOmissionStore(
        IOptions<CapabilitiesOmissionStoreOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        var resolved = options?.Value ?? new CapabilitiesOmissionStoreOptions();
        _entryTtl = resolved.EntryTtl > TimeSpan.Zero ? resolved.EntryTtl : CapabilitiesOmissionStoreOptions.DefaultEntryTtl;
        _maxEntries = Math.Max(1, resolved.MaxEntries);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task RecordAsync(CapabilitiesOmissionRecord omission, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = CapabilitiesOmissionSanitizer.ToEntry(omission, _entryTtl, _timeProvider);
        var key = new CapabilitiesOmissionKey(candidate.ResourceId, candidate.Protocol, candidate.Scope);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (candidate.ObservedAt >= existing.ObservedAt || existing.ExpiresAt <= now)
                {
                    _entries[key] = candidate;
                }

                return Task.CompletedTask;
            }

            if (_entries.Count >= _maxEntries)
            {
                EvictExpired(now);
            }

            if (_entries.Count >= _maxEntries)
            {
                EvictOldest();
            }

            _entries[key] = candidate;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CapabilitiesOmissionEntry>> ListAsync(
        CapabilitiesOmissionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var protocol = CapabilitiesOmissionSanitizer.NormalizeProtocolFilter(query.Protocol);
        var scope = CapabilitiesOmissionSanitizer.NormalizeFilter(query.Scope);
        var resourceId = CapabilitiesOmissionSanitizer.NormalizeFilter(query.ResourceId);
        var limit = CapabilitiesOmissionSanitizer.ClampLimit(query.Limit);
        var now = _timeProvider.GetUtcNow();

        List<CapabilitiesOmissionEntry> snapshot;
        lock (_gate)
        {
            EvictExpired(now);
            snapshot = new List<CapabilitiesOmissionEntry>(Math.Min(_entries.Count, limit));
            foreach (var entry in _entries.Values)
            {
                if (protocol is not null && !string.Equals(entry.Protocol, protocol, StringComparison.Ordinal))
                {
                    continue;
                }

                if (scope is not null && !string.Equals(entry.Scope, scope, StringComparison.Ordinal))
                {
                    continue;
                }

                if (resourceId is not null && !string.Equals(entry.ResourceId, resourceId, StringComparison.Ordinal))
                {
                    continue;
                }

                snapshot.Add(entry);
            }
        }

        snapshot.Sort(static (left, right) =>
        {
            var observedComparison = right.ObservedAt.CompareTo(left.ObservedAt);
            if (observedComparison != 0)
            {
                return observedComparison;
            }

            var resourceComparison = string.CompareOrdinal(left.ResourceId, right.ResourceId);
            if (resourceComparison != 0)
            {
                return resourceComparison;
            }

            var protocolComparison = string.CompareOrdinal(left.Protocol, right.Protocol);
            return protocolComparison != 0
                ? protocolComparison
                : string.CompareOrdinal(left.Scope, right.Scope);
        });

        if (snapshot.Count > limit)
        {
            snapshot.RemoveRange(limit, snapshot.Count - limit);
        }

        return Task.FromResult<IReadOnlyList<CapabilitiesOmissionEntry>>(snapshot);
    }

    private void EvictExpired(DateTimeOffset now)
    {
        List<CapabilitiesOmissionKey>? expired = null;
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var key in expired)
        {
            _entries.Remove(key);
        }
    }

    private void EvictOldest()
    {
        CapabilitiesOmissionKey? oldestKey = null;
        CapabilitiesOmissionEntry? oldestEntry = null;
        foreach (var (key, entry) in _entries)
        {
            if (oldestEntry is null
                || entry.ObservedAt < oldestEntry.ObservedAt
                || (entry.ObservedAt == oldestEntry.ObservedAt
                    && CompareKeys(key, oldestKey!) < 0))
            {
                oldestKey = key;
                oldestEntry = entry;
            }
        }

        if (oldestKey is not null)
        {
            _entries.Remove(oldestKey);
        }
    }

    private static int CompareKeys(CapabilitiesOmissionKey left, CapabilitiesOmissionKey right)
    {
        var resourceComparison = string.CompareOrdinal(left.ResourceId, right.ResourceId);
        if (resourceComparison != 0)
        {
            return resourceComparison;
        }

        var protocolComparison = string.CompareOrdinal(left.Protocol, right.Protocol);
        return protocolComparison != 0
            ? protocolComparison
            : string.CompareOrdinal(left.Scope, right.Scope);
    }
}
