// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed class InMemoryLayerUsageStore : ILayerUsageStore
{
    private readonly Lock _gate = new();
    private readonly Queue<LayerUsageRecord> _records = new();
    private readonly IOptionsMonitor<LayerUsageOptions> _options;
    private readonly TimeProvider _timeProvider;

    public InMemoryLayerUsageStore(IOptionsMonitor<LayerUsageOptions> options, TimeProvider timeProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public void Record(LayerUsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var current = _options.CurrentValue;
        var maxEntries = Math.Max(1, current.MaxEntries);

        lock (_gate)
        {
            PruneLocked(record.Timestamp, current.RetentionDays);
            while (_records.Count >= maxEntries)
            {
                _records.Dequeue();
            }

            _records.Enqueue(record);
        }
    }

    public int PruneExpired(DateTimeOffset now)
    {
        var retentionDays = _options.CurrentValue.RetentionDays;
        lock (_gate)
        {
            return PruneLocked(now, retentionDays);
        }
    }

    public LayerUsageRollupResponse GetRollup(DateTimeOffset? since = null)
    {
        var current = _options.CurrentValue;
        var now = _timeProvider.GetUtcNow();
        var byLayer = new Dictionary<string, LayerAccumulator>(StringComparer.OrdinalIgnoreCase);
        long totalRequests = 0;

        lock (_gate)
        {
            PruneLocked(now, current.RetentionDays);
            foreach (var record in _records)
            {
                if (since.HasValue && record.Timestamp < since.Value)
                {
                    continue;
                }

                totalRequests++;
                AccumulateRecord(byLayer, record);
            }
        }

        var entries = byLayer.Values
            .Select(static acc => acc.ToEntry())
            .OrderByDescending(static entry => entry.RequestCount)
            .ThenBy(static entry => entry.LayerId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new LayerUsageRollupResponse
        {
            Since = since,
            RetentionDays = Math.Max(1, current.RetentionDays),
            TotalSampledRequests = totalRequests,
            Layers = entries
        };
    }

    public IReadOnlyList<LayerUsageRecord> ListSince(DateTimeOffset? since = null)
    {
        var retentionDays = _options.CurrentValue.RetentionDays;
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            PruneLocked(now, retentionDays);
            return _records
                .Where(record => !since.HasValue || record.Timestamp >= since.Value)
                .ToArray();
        }
    }

    private int PruneLocked(DateTimeOffset now, int retentionDays)
    {
        var cutoff = now - TimeSpan.FromDays(Math.Max(1, retentionDays));
        var removed = 0;
        while (_records.Count > 0 && _records.Peek().Timestamp < cutoff)
        {
            _records.Dequeue();
            removed++;
        }

        return removed;
    }

    private static void AccumulateRecord(Dictionary<string, LayerAccumulator> byLayer, LayerUsageRecord record)
    {
        foreach (var layerId in record.LayerIds)
        {
            if (string.IsNullOrWhiteSpace(layerId))
            {
                continue;
            }

            if (!byLayer.TryGetValue(layerId, out var accumulator))
            {
                accumulator = new LayerAccumulator(layerId);
                byLayer[layerId] = accumulator;
            }

            accumulator.Add(record);
        }
    }

    private sealed class LayerAccumulator(string layerId)
    {
        private long _requestCount;
        private long _errorCount;
        private long _totalBytes;
        private double _totalDurationMs;
        private DateTimeOffset _lastSeenAt = DateTimeOffset.MinValue;

        public void Add(LayerUsageRecord record)
        {
            _requestCount++;
            if (record.StatusCode >= StatusCodes.Status400BadRequest)
            {
                _errorCount++;
            }

            _totalBytes += record.Bytes;
            _totalDurationMs += record.DurationMs;
            if (record.Timestamp > _lastSeenAt)
            {
                _lastSeenAt = record.Timestamp;
            }
        }

        public LayerUsageRollupEntry ToEntry() => new()
        {
            LayerId = layerId,
            RequestCount = _requestCount,
            ErrorCount = _errorCount,
            TotalBytes = _totalBytes,
            TotalDurationMs = _totalDurationMs,
            LastSeenAt = _lastSeenAt
        };
    }
}
