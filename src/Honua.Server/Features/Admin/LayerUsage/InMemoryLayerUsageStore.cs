// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Server.Features.Admin.LayerUsage;

// For servers whose catalog is not in PostgreSQL. The history belongs to this process, so it is lost
// on restart and is not shared between servers.
internal sealed class InMemoryLayerUsageStore : ILayerUsageStore
{
    internal const int Capacity = 10_000;

    private readonly Lock _gate = new();
    private readonly Queue<LayerUsageRecord> _records = new();

    public Task AppendAsync(IReadOnlyList<LayerUsageRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        lock (_gate)
        {
            foreach (var record in records)
            {
                _records.Enqueue(record);
            }

            TrimLocked(Capacity);
        }

        return Task.CompletedTask;
    }

    public Task<int> PruneAsync(LayerUsageRetention retention, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var before = _records.Count;
            while (_records.TryPeek(out var oldest) && oldest.Timestamp < retention.KeepSince)
            {
                _records.Dequeue();
            }

            TrimLocked(retention.MaxRows);
            return Task.FromResult(before - _records.Count);
        }
    }

    public Task<LayerUsageRollup> GetRollupAsync(LayerUsageWindow window, CancellationToken cancellationToken = default)
    {
        var records = Snapshot(window);
        var layers = records
            .SelectMany(static record => record.LayerIds.Select(layerId => (record.Service, LayerId: layerId, Record: record)))
            .GroupBy(static usage => (Service: usage.Service?.ToUpperInvariant(), LayerId: usage.LayerId.ToUpperInvariant()))
            .Select(static group => ToEntry([.. group]))
            .OrderByDescending(static entry => entry.RequestCount)
            .ThenBy(static entry => entry.Service, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.LayerId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Task.FromResult(new LayerUsageRollup
        {
            TotalSampledRequests = records.Length,
            OldestSampleAt = records.Length > 0 ? records.Min(static record => record.Timestamp) : null,
            Layers = [.. layers.Take(LayerUsageRollup.MaxLayers)],
            LayersTruncated = layers.Length > LayerUsageRollup.MaxLayers,
        });
    }

    public async IAsyncEnumerable<LayerUsageRecord> ReadAsync(
        LayerUsageWindow window,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var record in Snapshot(window))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void TrimLocked(int maxRows)
    {
        while (_records.Count > maxRows)
        {
            _records.Dequeue();
        }
    }

    private LayerUsageRecord[] Snapshot(LayerUsageWindow window)
    {
        lock (_gate)
        {
            return [.. _records.Where(record => record.Timestamp >= window.Since && record.Timestamp <= window.Until)];
        }
    }

    private static LayerUsageRollupEntry ToEntry((string? Service, string LayerId, LayerUsageRecord Record)[] usages) => new()
    {
        Service = usages[0].Service,
        LayerId = usages[0].LayerId,
        RequestCount = usages.Length,
        ErrorCount = usages.Count(static usage => usage.Record.IsError),
        TotalBytes = usages.Sum(static usage => usage.Record.Bytes),
        TotalDurationMs = usages.Sum(static usage => usage.Record.DurationMs),
        LastSeenAt = usages.Max(static usage => usage.Record.Timestamp),
    };
}
