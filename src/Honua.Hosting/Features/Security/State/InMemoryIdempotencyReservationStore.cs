// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;

namespace Honua.Infrastructure.Security;

// For a host with no system database, which is one process by definition, and for tests.
internal sealed class InMemoryIdempotencyReservationStore(TimeProvider? timeProvider = null) : IIdempotencyReservationStore
{
    private static readonly TimeSpan SweepCooldown = TimeSpan.FromMilliseconds(50);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _earliestExpiry = DateTimeOffset.MaxValue;
    private DateTimeOffset _nextSweepAt = DateTimeOffset.MinValue;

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
            if (!_entries.TryGetValue(reservation.ScopeKey, out var current)
                || current.Receipt is not null
                || current.ReservationToken != reservation.ReservationToken)
            {
                return Task.FromResult(false);
            }

            _entries[reservation.ScopeKey] = current with { ExpiresAt = _timeProvider.GetUtcNow().Add(reservationWindow) };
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

    private void PruneExpiredIfDue(DateTimeOffset now)
    {
        if (now < _earliestExpiry || now < _nextSweepAt)
        {
            return;
        }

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
