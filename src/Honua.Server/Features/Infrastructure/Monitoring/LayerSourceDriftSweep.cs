// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Infrastructure.Monitoring;

internal sealed record LayerSourceDriftCheck(LayerSourceDriftEntry? Drift)
{
    public static LayerSourceDriftCheck NoDrift { get; } = new(Drift: null);

    public static LayerSourceDriftCheck Inconclusive { get; } = NoDrift with { Conclusive = false };

    public static LayerSourceDriftCheck Unsupported { get; } = Inconclusive with { ConnectionUnsupported = true };

    public bool Conclusive { get; init; } = true;

    public bool ConnectionUnsupported { get; init; }

    public DateTimeOffset? ObservedAt { get; init; }
}

// Keeps the last result for every storage layer, so a scan that stops early continues with the remaining layers on the next pass.
internal sealed class LayerSourceDriftSweep(TimeProvider clock)
{
    internal static readonly TimeSpan UnreachableConnectionRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RecentFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<int, LayerSourceDriftCheck> _checks = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _connectionRetryAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, long> _inspectionOrder = new();
    private long _inspectionCount;
    private int _passRunning;
    private TimedScan? _latest;

    private sealed record TimedScan(DateTimeOffset At, LayerSourceDriftScanResult Scan);

    public TimeProvider Clock => clock;

    public LayerSourceDriftScanResult? RecentSummary
        => Volatile.Read(ref _latest) is { } latest && clock.GetUtcNow() - latest.At < RecentFor ? latest.Scan : null;

    public bool TryBeginPass() => Interlocked.CompareExchange(ref _passRunning, 1, 0) == 0;

    public void EndPass() => Volatile.Write(ref _passRunning, 0);

    public int[] LeastRecentlyInspectedFirst(IEnumerable<int> storageLayerIds)
        => [.. storageLayerIds.OrderBy(id => _inspectionOrder.GetValueOrDefault(id)).ThenBy(static id => id)];

    public void RecordInspection(int storageLayerId, LayerSourceDriftCheck check)
    {
        var order = Interlocked.Increment(ref _inspectionCount);
        _inspectionOrder[storageLayerId] = order;
        var timestamped = check.Conclusive && check.ObservedAt is null
            ? check with { ObservedAt = clock.GetUtcNow() }
            : check;
        _checks.AddOrUpdate(
            storageLayerId,
            timestamped,
            (_, previous) => check.Conclusive
                ? timestamped
                : previous with { Conclusive = false, ConnectionUnsupported = check.ConnectionUnsupported });
    }

    // A skipped layer keeps its place in the order, so it is inspected before the layer that made its connection wait.
    public void RecordSkipped(int storageLayerId)
        => _checks.AddOrUpdate(
            storageLayerId,
            LayerSourceDriftCheck.Inconclusive,
            static (_, previous) => previous with { Conclusive = false });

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
            _inspectionOrder.TryRemove(removed, out _);
        }
    }

    public LayerSourceDriftScanResult Summarize(IReadOnlyList<int> storageLayerIds)
    {
        var results = storageLayerIds
            .Select(id => (Id: id, Check: _checks.GetValueOrDefault(id)))
            .ToArray();
        var observedTimestamps = results
            .Select(static result => result.Check?.ObservedAt)
            .OfType<DateTimeOffset>()
            .ToArray();
        var scan = new LayerSourceDriftScanResult(results.Select(result => result.Check?.Drift).OfType<LayerSourceDriftEntry>().ToArray())
        {
            Truncated = results.Any(result => result.Check is null),
            FailedLayerChecks = results.Count(result => result.Check is { Conclusive: false }),
            UnsupportedLayers = results.Count(result => result.Check is { ConnectionUnsupported: true }),
            UncheckedLayerIds = results.Where(result => result.Check is not { Conclusive: true }).Select(result => result.Id).ToArray(),
            OldestObservedAt = observedTimestamps.Length > 0 ? observedTimestamps.Min() : null,
        };
        Volatile.Write(ref _latest, new TimedScan(clock.GetUtcNow(), scan));

        return scan;
    }
}
