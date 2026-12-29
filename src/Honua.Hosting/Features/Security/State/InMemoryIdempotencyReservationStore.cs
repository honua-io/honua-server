// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;

namespace Honua.Infrastructure.Security;

// For a host with no system database, which is one process by definition, and for tests.
internal sealed class InMemoryIdempotencyReservationStore : IIdempotencyReservationStore
{
    internal const int DefaultMaxEntries = 50_000;
    private static readonly TimeSpan SweepCooldown = TimeSpan.FromMilliseconds(50);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private DateTimeOffset _earliestExpiry = DateTimeOffset.MaxValue;
    private DateTimeOffset _nextSweepAt = DateTimeOffset.MinValue;

    public InMemoryIdempotencyReservationStore(TimeProvider? timeProvider = null)
        : this(timeProvider, DefaultMaxEntries)
    {
    }

    private InMemoryIdempotencyReservationStore(TimeProvider? timeProvider, int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxEntries = maxEntries;
    }

    internal static InMemoryIdempotencyReservationStore CreateWithCapacity(TimeProvider? timeProvider, int maxEntries)
        => new(timeProvider, maxEntries);

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(TryGetLive(scopeKey, out var entry) ? entry.Receipt : null);
        }
    }

    public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            PruneExpiredIfDue(now);
            if (TryGetLive(scopeKey, out _))
            {
                return Task.FromResult<IdempotencyReservation?>(null);
            }

            EnsureCapacityLocked(scopeKey, now);
            var reservation = new IdempotencyReservation(scopeKey, Guid.NewGuid().ToString("N"));
            var expiresAt = now.Add(reservationWindow);
            _entries[scopeKey] = new Entry(reservation.ReservationToken, Receipt: null, expiresAt);
            if (expiresAt < _earliestExpiry)
            {
                _earliestExpiry = expiresAt;
            }

            return Task.FromResult<IdempotencyReservation?>(reservation);
        }
    }

    public Task<bool> CompleteAsync(
        IdempotencyReceiptWrite write,
        TimeSpan receiptRetention,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            PruneExpiredIfDue(now);
            if (TryGetLive(write.Reservation.ScopeKey, out var current)
                && (current.Receipt is not null || current.ReservationToken != write.Reservation.ReservationToken))
            {
                return Task.FromResult(false);
            }

            EnsureCapacityLocked(write.Reservation.ScopeKey, now);
            var expiresAt = now.Add(receiptRetention);
            _entries[write.Reservation.ScopeKey] = new Entry(
                write.Reservation.ReservationToken, write.Payload.ToArray(), expiresAt);
            if (expiresAt < _earliestExpiry)
            {
                _earliestExpiry = expiresAt;
            }

            return Task.FromResult(true);
        }
    }

    public Task<bool> ExtendAsync(
        IdempotencyReservation reservation,
        TimeSpan reservationWindow,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (!_entries.TryGetValue(reservation.ScopeKey, out var current))
            {
                return Task.FromResult(false);
            }

            if (current.ExpiresAt <= now)
            {
                _entries.Remove(reservation.ScopeKey);
                return Task.FromResult(false);
            }

            if (current.Receipt is not null || current.ReservationToken != reservation.ReservationToken)
            {
                return Task.FromResult(false);
            }

            var expiresAt = now.Add(reservationWindow);
            _entries[reservation.ScopeKey] = current with { ExpiresAt = expiresAt };
            if (expiresAt < _earliestExpiry)
            {
                _earliestExpiry = expiresAt;
            }

            return Task.FromResult(true);
        }
    }

    public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(reservation.ScopeKey, out var current)
                && current.Receipt is null
                && current.ReservationToken == reservation.ReservationToken)
            {
                _entries.Remove(reservation.ScopeKey);
            }

            return Task.CompletedTask;
        }
    }

    private void EnsureCapacityLocked(string scopeKey, DateTimeOffset now)
    {
        if (_entries.ContainsKey(scopeKey) || _entries.Count < _maxEntries)
        {
            return;
        }

        SweepExpiredLocked(now);
        while (_entries.Count >= _maxEntries)
        {
            string? oldestKey = null;
            var oldestExpiry = DateTimeOffset.MaxValue;
            foreach (var (key, entry) in _entries)
            {
                if (oldestKey is null || entry.ExpiresAt < oldestExpiry)
                {
                    oldestKey = key;
                    oldestExpiry = entry.ExpiresAt;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            _entries.Remove(oldestKey);
        }
    }

    private void PruneExpiredIfDue(DateTimeOffset now)
    {
        if (now < _earliestExpiry || now < _nextSweepAt)
        {
            return;
        }

        SweepExpiredLocked(now);
    }

    private void SweepExpiredLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        var minLive = DateTimeOffset.MaxValue;
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
            else if (entry.ExpiresAt < minLive)
            {
                minLive = entry.ExpiresAt;
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }
        }

        _earliestExpiry = minLive;
        _nextSweepAt = now.Add(SweepCooldown);
    }

    private bool TryGetLive(string scopeKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Entry? entry)
    {
        if (_entries.TryGetValue(scopeKey, out entry) && entry.ExpiresAt > _timeProvider.GetUtcNow())
        {
            return true;
        }

        _entries.Remove(scopeKey);
        entry = null;
        return false;
    }

    private sealed record Entry(string ReservationToken, byte[]? Receipt, DateTimeOffset ExpiresAt);
}
