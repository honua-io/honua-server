// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Infrastructure.Monitoring;

internal sealed record LayerSourceDriftCheck(bool Conclusive, LayerSourceDriftEntry? Drift)
{
    public static LayerSourceDriftCheck Inconclusive { get; } = new(false, null);
}

// Keeps the last result for every storage layer, so a scan that stops early resumes at the next layer on the next pass.
internal sealed class LayerSourceDriftSweep(TimeProvider clock)
{
    internal static readonly TimeSpan UnreachableConnectionRetry = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<int, LayerSourceDriftCheck> _checks = new();
    private readonly Dictionary<string, DateTimeOffset> _connectionRetryAt = new(StringComparer.OrdinalIgnoreCase);
    private int _lastLayerId = -1;
    private int _passRunning;

    public TimeProvider Clock => clock;

    public bool TryBeginPass() => Interlocked.CompareExchange(ref _passRunning, 1, 0) == 0;

    public void EndPass() => Volatile.Write(ref _passRunning, 0);

    public IEnumerable<int> LayersFromResumePoint(IReadOnlyList<int> orderedLayerIds)
    {
        var resumeAfter = _lastLayerId;
        return orderedLayerIds.Where(id => id > resumeAfter)
            .Concat(orderedLayerIds.Where(id => id <= resumeAfter));
    }

    public void Record(int storageLayerId, LayerSourceDriftCheck check)
    {
        _lastLayerId = storageLayerId;
        _checks.AddOrUpdate(
            storageLayerId,
            check,
            (_, previous) => check.Conclusive ? check : previous with { Conclusive = false });
    }

    public bool IsAwaitingRetry(string? connectionId)
        => connectionId is not null
            && _connectionRetryAt.TryGetValue(connectionId, out var retryAt)
            && clock.GetUtcNow() < retryAt;

    public void PostponeConnection(string? connectionId)
    {
        if (connectionId is not null)
        {
            _connectionRetryAt[connectionId] = clock.GetUtcNow() + UnreachableConnectionRetry;
        }
    }

    public void ForgetLayersExcept(IReadOnlySet<int> storageLayerIds)
    {
        foreach (var removed in _checks.Keys.Where(id => !storageLayerIds.Contains(id)))
        {
            _checks.TryRemove(removed, out _);
        }
    }

    public LayerSourceDriftScanResult Summarize(IReadOnlyList<int> storageLayerIds)
    {
        var results = storageLayerIds
            .Select(id => (Id: id, Check: _checks.GetValueOrDefault(id)))
            .ToArray();
        return new LayerSourceDriftScanResult(results.Select(result => result.Check?.Drift).OfType<LayerSourceDriftEntry>().ToArray())
        {
            Truncated = results.Any(result => result.Check is null),
            FailedLayerChecks = results.Count(result => result.Check is { Conclusive: false }),
            UncheckedLayerIds = results.Where(result => result.Check is not { Conclusive: true }).Select(result => result.Id).ToArray(),
        };
    }
}
