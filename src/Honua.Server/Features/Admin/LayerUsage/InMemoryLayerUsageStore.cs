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
        var byLayer = new Dictionary<LayerKey, LayerAccumulator>(LayerKeyComparer.Instance);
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
            .ThenBy(static entry => entry.Service, StringComparer.OrdinalIgnoreCase)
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

    private static void AccumulateRecord(Dictionary<LayerKey, LayerAccumulator> byLayer, LayerUsageRecord record)
    {
        var service = string.IsNullOrWhiteSpace(record.Service) ? null : record.Service.Trim();
        foreach (var layerId in record.LayerIds)
        {
            if (string.IsNullOrWhiteSpace(layerId))
            {
                continue;
            }

            var key = new LayerKey(service ?? string.Empty, layerId);
            if (!byLayer.TryGetValue(key, out var accumulator))
            {
                accumulator = new LayerAccumulator(service, layerId);
                byLayer[key] = accumulator;
            }

            accumulator.Add(record);
        }
    }

    private readonly record struct LayerKey(string Service, string LayerId);

    private sealed class LayerKeyComparer : IEqualityComparer<LayerKey>
    {
        public static readonly LayerKeyComparer Instance = new();

        public bool Equals(LayerKey x, LayerKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Service, y.Service) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.LayerId, y.LayerId);

        public int GetHashCode(LayerKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Service),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.LayerId));
    }

    private sealed class LayerAccumulator(string? service, string layerId)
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
            Service = service,
            LayerId = layerId,
            RequestCount = _requestCount,
            ErrorCount = _errorCount,
            TotalBytes = _totalBytes,
            TotalDurationMs = _totalDurationMs,
            LastSeenAt = _lastSeenAt
        };
    }
}
