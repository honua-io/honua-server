// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Security;

// For a host with no system database, which is one process by definition, and for tests.
internal sealed class InMemoryTokenReplayStore : ITokenReplayStore
{
    internal const int DefaultMaxEntries = 50_000;
    private static readonly TimeSpan SweepCooldown = TimeSpan.FromMilliseconds(50);

    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private DateTimeOffset _earliestExpiry = DateTimeOffset.MaxValue;
    private DateTimeOffset _nextSweepAt = DateTimeOffset.MinValue;

    public InMemoryTokenReplayStore(TimeProvider? timeProvider = null)
        : this(timeProvider, DefaultMaxEntries)
    {
    }

    private InMemoryTokenReplayStore(TimeProvider? timeProvider, int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxEntries = maxEntries;
    }

    internal static InMemoryTokenReplayStore CreateWithCapacity(TimeProvider? timeProvider, int maxEntries)
        => new(timeProvider, maxEntries);

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _registrations.Count;
            }
        }
    }

    public Task<TokenReplayRegistrationOutcome> TryRegisterAsync(
        TokenReplayRegistrationRequest request,
        CancellationToken cancellationToken)
        => Task.FromResult(Register(request));

    public Task<bool> TryRebindAsync(TokenReplayRebinding rebinding, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!TryGetLive(rebinding.ReplayKey, out var current)
                || (current.Marker != rebinding.FromMarker && current.Marker != rebinding.ToMarker))
            {
                return Task.FromResult(false);
            }

            _registrations[rebinding.ReplayKey] = current with { Marker = rebinding.ToMarker };
            return Task.FromResult(true);
        }
    }

    public bool TryRegister(TokenReplayRegistrationRequest request) => Register(request).Registered;

    private TokenReplayRegistrationOutcome Register(TokenReplayRegistrationRequest request)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            PruneExpiredIfDue(now);
            if (TryGetLive(request.ReplayKey, out var existing))
            {
                return new TokenReplayRegistrationOutcome(Registered: false, existing.Marker);
            }

            EnsureCapacityLocked(now);
            var expiresAt = now.Add(request.Lifetime);
            _registrations[request.ReplayKey] = new Registration(request.Marker, expiresAt);
            if (expiresAt < _earliestExpiry)
            {
                _earliestExpiry = expiresAt;
            }

            return new TokenReplayRegistrationOutcome(Registered: true, ExistingMarker: null);
        }
    }

    private void EnsureCapacityLocked(DateTimeOffset now)
    {
        if (_registrations.Count < _maxEntries)
        {
            return;
        }

        SweepExpiredLocked(now);
        while (_registrations.Count >= _maxEntries)
        {
            string? oldestKey = null;
            var oldestExpiry = DateTimeOffset.MaxValue;
            foreach (var (key, registration) in _registrations)
            {
                if (oldestKey is null || registration.ExpiresAt < oldestExpiry)
                {
                    oldestKey = key;
                    oldestExpiry = registration.ExpiresAt;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            _registrations.Remove(oldestKey);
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
        foreach (var (key, registration) in _registrations)
        {
            if (registration.ExpiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
            else if (registration.ExpiresAt < minLive)
            {
                minLive = registration.ExpiresAt;
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _registrations.Remove(key);
            }
        }

        _earliestExpiry = minLive;
        _nextSweepAt = now.Add(SweepCooldown);
    }

    private bool TryGetLive(string replayKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Registration? registration)
    {
        if (_registrations.TryGetValue(replayKey, out registration) && registration.ExpiresAt > _timeProvider.GetUtcNow())
        {
            return true;
        }

        _registrations.Remove(replayKey);
        registration = null;
        return false;
    }

    private sealed record Registration(string Marker, DateTimeOffset ExpiresAt);
}
